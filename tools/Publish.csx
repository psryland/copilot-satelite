#!/usr/bin/env dotnet-script
// Publishes the self-contained application and packages it as a per-user WiX MSI. The application and the MSI are
// Authenticode-signed with the Azure Artifact Signing account named in tools/signing.json.
//
//   dotnet script tools/Publish.csx               (release: signing is required)
//   dotnet script tools/Publish.csx -- --unsigned (local or fork build without access to the signing account)
//
// Signing needs the Sign CLI ('dotnet tool install -g sign --prerelease') and an Azure CLI login ('az login') with an
// account allowed to sign with that account. Set SIGN_AZURE_CONFIG_DIR to use a separate Azure CLI profile for signing.

using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

var root = Path.GetFullPath(Directory.GetCurrentDirectory());
if (!File.Exists(Path.Combine(root, "CopilotSatelite.slnx")))
	throw new Exception("Run this from the root of the repository.");

// An unsigned build must be asked for, so a release is never published unsigned by accident
var sign = !Args.Contains("--unsigned");
var signing = sign ? LoadSigning(Path.Combine(root, "tools", "signing.json")) : null;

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

// Sign the application before WiX packages it, so the installed copy carries the signature too
if (signing is not null)
	Sign(signing, Directory.EnumerateFiles(staging, "*.*", SearchOption.AllDirectories).Where(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList());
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

// The MSI is signed last, because signing changes the file
if (signing is not null)
	Sign(signing, [package]);

var size = new FileInfo(package).Length / (1024.0 * 1024.0);
Console.WriteLine($"Packaged {package} ({size:0.0} MB)");
if (signing is null)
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

// The Azure Artifact Signing account and certificate profile that release builds are signed with.
record Signing(string endpoint, string account, string certificate_profile, string tenant_id, string description, string description_url);

// Reads the signing settings. They name the signing account but hold no credentials; access comes from the Azure CLI login.
Signing LoadSigning(string path)
{
	// A missing or incomplete file would otherwise surface as a confusing Sign CLI error
	var settings = JsonSerializer.Deserialize<Signing>(File.ReadAllText(path)) ?? throw new Exception($"{path} is empty.");
	if (new[] { settings.endpoint, settings.account, settings.certificate_profile, settings.tenant_id, settings.description, settings.description_url }.Any(string.IsNullOrWhiteSpace))
		throw new Exception($"{path} must set endpoint, account, certificate_profile, tenant_id, description and description_url.");

	return settings;
}

// Authenticode-signs the files in place with Azure Artifact Signing, then checks each one has a valid signature.
void Sign(Signing settings, IReadOnlyList<string> files)
{
	// AZURE_TENANT_ID pins the token to the tenant that owns the signing account, and SIGN_AZURE_CONFIG_DIR optionally
	// selects an Azure CLI profile logged in to that tenant without changing the profile used for everyday work.
	Console.WriteLine($"Signing {files.Count} file(s) with Azure Artifact Signing");
	var start = new ProcessStartInfo("sign") { WorkingDirectory = root, UseShellExecute = false };
	start.Environment["AZURE_TENANT_ID"] = settings.tenant_id;
	var config_dir = Environment.GetEnvironmentVariable("SIGN_AZURE_CONFIG_DIR");
	if (!string.IsNullOrEmpty(config_dir))
		start.Environment["AZURE_CONFIG_DIR"] = config_dir;

	foreach (var argument in new[] {
		"code", "trusted-signing",
		"--trusted-signing-endpoint", settings.endpoint,
		"--trusted-signing-account", settings.account,
		"--trusted-signing-certificate-profile", settings.certificate_profile,
		"--azure-credential-type", "azure-cli",
		"--description", settings.description,
		"--description-url", settings.description_url,
		"--verbosity", "Warning" }.Concat(files))
		start.ArgumentList.Add(argument);

	// The Sign CLI is a dotnet global tool, so a missing install is the most likely failure
	Process process;
	try
	{
		process = Process.Start(start);
	}
	catch (System.ComponentModel.Win32Exception)
	{
		throw new Exception("The Sign CLI was not found. Install it with 'dotnet tool install -g sign --prerelease', or pass '-- --unsigned' for a build that will not be released.");
	}
	using (process)
	{
		process.WaitForExit();
		if (process.ExitCode != 0)
			throw new Exception($"Signing failed with exit code {process.ExitCode}. Check 'az login' is signed in to tenant {settings.tenant_id}, or pass '-- --unsigned' for a build that will not be released.");
	}

	// The Sign CLI can succeed without signing a file it does not recognise, so check that Windows trusts each signature
	foreach (var file in files)
	{
		var check = new ProcessStartInfo("pwsh") { UseShellExecute = false, RedirectStandardOutput = true };
		foreach (var argument in new[] { "-NoProfile", "-Command", "(Get-AuthenticodeSignature -LiteralPath $env:SIGNED_FILE).Status" })
			check.ArgumentList.Add(argument);
		check.Environment["SIGNED_FILE"] = file;

		using var verify = Process.Start(check) ?? throw new Exception("Could not start pwsh to check signatures.");
		var status = verify.StandardOutput.ReadToEnd().Trim();
		verify.WaitForExit();
		if (status != "Valid")
			throw new Exception($"{file} is not validly signed after signing (status: {status}).");
	}
}

// Prevents the MSI filename and Windows application metadata from disagreeing about the release.
void VerifyVersion(string file, string expected)
{
	var actual = FileVersionInfo.GetVersionInfo(file).ProductVersion;
	if (actual != expected)
		throw new Exception($"{Path.GetFileName(file)} reports version {actual ?? "(missing)"} instead of {expected}.");
}
