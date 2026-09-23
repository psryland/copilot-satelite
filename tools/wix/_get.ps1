# Resolve downloads relative to this script so the bootstrap works from any current directory.
$script_path = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location
Set-Location -Path $script_path
try
{
	if (!(Test-Path -Path "wix"))
	{
		if (!(Test-Path -Path "wix314-binaries.zip"))
		{
			Invoke-WebRequest `
				-Uri "https://github.com/wixtoolset/wix3/releases/download/wix3141rtm/wix314-binaries.zip" `
				-OutFile "wix314-binaries.zip"
		}
		Expand-Archive -Path "wix314-binaries.zip" -DestinationPath "wix"
	}
}
finally
{
	Pop-Location
}
