#!/usr/bin/env dotnet-script
// Publishes the self-contained application and packages it as a per-user WiX MSI.
//
//   dotnet script tools/Publish.csx

using System.Diagnostics;
using System.Xml.Linq;

var root = Path.GetFullPath(Directory.GetCurrentDirectory());
if (!File.Exists(Path.Combine(root, "CopilotSatelite.slnx")))
	throw new Exception("Run this from the root of the repository.");

var version = XDocument.Load(Path.Combine(root, "Directory.Build.props"))
	.Descendants("VersionPrefix")
	.Single()
	.Value;
var staging = Path.Combine(root, "artifacts", "publish");
var wix_object = Path.Combine(root, "artifacts", "installer.wixobj");
var installer = Path.Combine(root, "installer", "installer.wxs");
var package = Path.Combine(root, "artifacts", $"CopilotSateliteInstaller_v{version}.msi");
var obsolete_setup = Path.Combine(root, "artifacts", "CopilotSatelite-Setup.exe");
var obsolete_zip = Path.Combine(root, "artifacts", "CopilotSatelite-win-x64.zip");

// A previous run must not leave obsolete files in the staged payload or ambiguous downloads beside the MSI.
if (Directory.Exists(staging))
	Directory.Delete(staging, recursive: true);
foreach (var file in new[] { wix_object, package, obsolete_setup, obsolete_zip })
{
	if (File.Exists(file))
		File.Delete(file);
}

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

// These two files prove the MSI can install both halves of the product rather than a tray application whose
// sessions can never reach it.
var application = Path.Combine(staging, "CopilotSatelite.exe");
var extension = Path.Combine(staging, "extension", "extension.mjs");
if (!File.Exists(application))
	throw new Exception($"The application is missing from the published output: {application}");
if (!File.Exists(extension))
	throw new Exception($"The session extension is missing from the published output: {extension}");

VerifyVersion(application, version);
Run("pwsh", $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(root, "tools", "wix", "_get.ps1")}\"");

var wix = Path.Combine(root, "tools", "wix", "wix");
Run(Path.Combine(wix, "candle.exe"), string.Join(" ",
	"-nologo",
	"-arch", "x64",
	$"-dProjDir=\"{root}\"",
	$"-dTargetDir=\"{staging}\"",
	$"-dProductVersion={version}",
	$"-out \"{wix_object}\"",
	$"\"{installer}\""));
Run(Path.Combine(wix, "light.exe"), string.Join(" ",
	"-nologo",
	"-ext", "WixUIExtension",
	"-ext", "WixUtilExtension",
	$"-out \"{package}\"",
	$"\"{wix_object}\""));

if (!File.Exists(package))
	throw new Exception($"WiX did not create the expected installer: {package}");

var size = new FileInfo(package).Length / (1024.0 * 1024.0);
Console.WriteLine($"Packaged {package} ({size:0.0} MB)");
Console.WriteLine("This MSI is not signed, so Windows will report an unknown publisher.");

// Runs one build tool and fails publishing immediately with the command that did not succeed.
void Run(string file, string arguments)
{
	var start = new ProcessStartInfo(file, arguments) { WorkingDirectory = root, UseShellExecute = false };
	using var process = Process.Start(start) ?? throw new Exception($"Could not start {file}.");
	process.WaitForExit();
	if (process.ExitCode != 0)
		throw new Exception($"{file} {arguments} failed with exit code {process.ExitCode}.");
}

// Prevents the MSI filename and Windows application metadata from disagreeing about the release.
void VerifyVersion(string file, string expected)
{
	var actual = FileVersionInfo.GetVersionInfo(file).ProductVersion;
	if (actual != expected)
		throw new Exception($"{Path.GetFileName(file)} reports version {actual ?? "(missing)"} instead of {expected}.");
}
