#!/usr/bin/env dotnet-script
// Builds the download a user installs from.
//
// The result is one setup executable containing the application and session extension. It extracts the
// payload temporarily and delegates to the application's existing per-user installer.
//
//   dotnet script tools/Publish.csx

using System.Diagnostics;
using System.IO.Compression;

var root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory()));
if (!File.Exists(Path.Combine(root, "CopilotSatelite.slnx")))
	throw new Exception("Run this from the root of the repository.");

var staging = Path.Combine(root, "artifacts", "publish");
var setup_staging = Path.Combine(root, "artifacts", "setup");
var payload = Path.Combine(root, "artifacts", "CopilotSatelite-payload.zip");
var package = Path.Combine(root, "artifacts", "CopilotSatelite-Setup.exe");
var legacy_package = Path.Combine(root, "artifacts", "CopilotSatelite-win-x64.zip");

// A previous run's files must not survive into this one, or the package would contain a mixture of versions.
if (Directory.Exists(staging))
	Directory.Delete(staging, recursive: true);
if (Directory.Exists(setup_staging))
	Directory.Delete(setup_staging, recursive: true);
if (File.Exists(payload))
	File.Delete(payload);
if (File.Exists(package))
	File.Delete(package);
if (File.Exists(legacy_package))
	File.Delete(legacy_package);

Run("dotnet", string.Join(" ",
	"publish", "src/CopilotSatelite.Tray/CopilotSatelite.Tray.csproj",
	"-c", "Release",
	"-r", "win-x64",
	"--self-contained", "true",
	"-p:PublishSingleFile=true",
	"-p:IncludeNativeLibrariesForSelfExtract=true",
	"-p:EnableCompressionInSingleFile=true",
	"-p:DebugType=none",
	$"-o \"{staging}\""));

// A package without the extension would install an application whose sessions can never reach it, and the
// failure would only show up later as a session that silently refuses to connect.
var extension = Path.Combine(staging, "extension", "extension.mjs");
if (!File.Exists(extension))
	throw new Exception($"The session extension is missing from the published output: {extension}");

var application = Path.Combine(staging, "CopilotSatelite.exe");
if (!File.Exists(application))
	throw new Exception($"The application is missing from the published output: {application}");

try
{
	// The setup project embeds this archive as a resource, leaving no adjacent files for the user to manage.
	ZipFile.CreateFromDirectory(staging, payload, CompressionLevel.Optimal, includeBaseDirectory: false);
	Run("dotnet", string.Join(" ",
		"publish", "src/CopilotSatelite.Setup/CopilotSatelite.Setup.csproj",
		"-c", "Release",
		"-r", "win-x64",
		"--self-contained", "true",
		"-p:PublishSingleFile=true",
		"-p:IncludeNativeLibrariesForSelfExtract=true",
		"-p:EnableCompressionInSingleFile=true",
		"-p:DebugType=none",
		$"-p:PayloadPath=\"{payload}\"",
		$"-o \"{setup_staging}\""));

	var built = Path.Combine(setup_staging, "CopilotSatelite-Setup.exe");
	if (!File.Exists(built))
		throw new Exception($"The setup executable is missing from the published output: {built}");

	File.Copy(built, package);
	Run(package, "--verify");
}
finally
{
	// The archive is an intermediate embedded into Setup.exe, not a second distributable.
	if (File.Exists(payload))
		File.Delete(payload);
	if (Directory.Exists(setup_staging))
		Directory.Delete(setup_staging, recursive: true);
}

var size = new FileInfo(package).Length / (1024.0 * 1024.0);
Console.WriteLine($"Packaged {package} ({size:0.0} MB)");
Console.WriteLine("This setup is not signed, so Windows will warn that the publisher is unknown the first time it runs.");

void Run(string file, string arguments)
{
	var start = new ProcessStartInfo(file, arguments) { WorkingDirectory = root, UseShellExecute = false };
	using var process = Process.Start(start) ?? throw new Exception($"Could not start {file}.");
	process.WaitForExit();
	if (process.ExitCode != 0)
		throw new Exception($"{file} {arguments} failed with exit code {process.ExitCode}.");
}
