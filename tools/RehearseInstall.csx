#!/usr/bin/env dotnet-script
// Rehearses an installation using the real published payload, into a temporary folder, without touching the
// registry or the user's own installation. Run tools/Publish.csx first.
//
//   dotnet script tools/RehearseInstall.csx

// The published application is a single file with the library inside it, so the rehearsal refers to the
// library from the build it was made from.
#r "../src/CopilotSatelite.Core/bin/Release/net10.0-windows/CopilotSatelite.Core.dll"

using CopilotSatelite.Core;

var root = Directory.GetCurrentDirectory();
var source = Path.Combine(root, "artifacts", "publish");
if (!File.Exists(Path.Combine(source, "CopilotSatelite.exe")))
	throw new Exception("Run tools/Publish.csx first.");

// The data folder sits beside the installation folder rather than inside it, as it does on a real machine.
var rehearsal = Path.Combine(Path.GetTempPath(), "CopilotSateliteRehearsal", Guid.NewGuid().ToString("N"));
var target = Path.Combine(rehearsal, "Programs", "CopilotSatelite");
var data = Path.Combine(rehearsal, "CopilotSatelite");

// Stands in for Copilot's own extensions folder, so a rehearsal cannot add or remove an extension that the
// Copilot on this machine would then load.
var extensions = Path.Combine(rehearsal, ".copilot", "extensions", Setup.ExtensionName);
var startup = new Recorded();

try
{
	Setup.Install(source, target, "0.5.0", startup, start_with_windows: true, extensions);
	var first = Setup.Read(target) ?? throw new Exception("No installation was recorded.");
	Report("installed", first, target, extensions, startup);

	Setup.Install(source, target, "0.6.0", startup, start_with_windows: true, extensions);
	Report("updated", Setup.Read(target)!, target, extensions, startup);

	var back = Setup.Rollback(target, startup);
	Report($"put back to {back.Version}", Setup.Read(target)!, target, extensions, startup);

	Directory.CreateDirectory(data);
	File.WriteAllText(Path.Combine(data, "machine.json"), "{}");
	Setup.Uninstall(target, startup, data);

	Console.WriteLine($"removed: installation folder present = {Directory.Exists(target)}, extension present = {Directory.Exists(extensions)}, data present = {Directory.Exists(data)}, starts with Windows = {startup.Enabled}");
}
finally
{
	if (Directory.Exists(rehearsal))
		Directory.Delete(rehearsal, recursive: true);
}

void Report(string what, InstallManifest manifest, string target, string extensions, Recorded startup)
{
	var application = File.Exists(Path.Combine(target, "CopilotSatelite.exe"));

	// The copy Copilot would actually load, which is the one that decides whether any of this works.
	var loadable = File.Exists(Path.Combine(extensions, "extension.mjs"));
	Console.WriteLine($"{what}: version {manifest.Version}, {manifest.Files.Count} files, application = {application}, extension Copilot can load = {loadable} ({manifest.ExtensionFiles.Count} files), starts with Windows = {startup.Enabled}");
}

// Stands in for the registry so a rehearsal cannot change what this machine runs at sign-in.
class Recorded : IStartupEntry
{
	public bool Enabled { get; private set; }
	public void Enable(string command) => Enabled = true;
	public void Disable() => Enabled = false;
}
