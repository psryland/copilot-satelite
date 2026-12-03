# Builds the Debug tray application from this checkout and starts it, replacing any copy already running from the same build output.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\CopilotSatelite.Tray\CopilotSatelite.Tray.csproj'
$exe = Join-Path $root 'src\CopilotSatelite.Tray\bin\Debug\net10.0-windows\CopilotSatelite.exe'

# A running copy locks the build output, and the single-instance guard would refuse a second one, so only the copy from this checkout is stopped.
Get-Process CopilotSatelite -ErrorAction SilentlyContinue |
	Where-Object { $_.Path -eq $exe } |
	ForEach-Object { Stop-Process -Id $_.Id; $_.WaitForExit() }

dotnet build $project -c Debug --nologo -v q
if ($LASTEXITCODE -ne 0)
{
	exit $LASTEXITCODE
}

# Copilot loads the session extension from a fixed folder, so the checkout's copy is installed there to match the tray's protocol.
# Sessions only load it when they start, so already-running sessions keep the old copy until they are restarted.
$extension_source = Join-Path $root 'src\extension'
$extension_target = Join-Path $env:USERPROFILE '.copilot\extensions\copilot-satelite'
New-Item -ItemType Directory -Force $extension_target | Out-Null
Get-ChildItem $extension_source -File | Where-Object { $_.Extension -in '.mjs', '.json' } | Copy-Item -Destination $extension_target -Force
Write-Host "Session extension installed: $extension_target"

# Started detached so the tray outlives the script that launched it.
$process = Start-Process $exe -PassThru
Write-Host "Copilot Satelite (Debug) started, PID $($process.Id): $exe"
