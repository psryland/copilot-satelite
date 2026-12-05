#!/usr/bin/env pwsh
#Requires -Version 7
# Copilot Satelite — decide who may use your relay.
#
# The relay refuses every request except /healthz unless it carries a bearer token whose SHA-256 hash is in the relay's
# 'relay-clients' secret. This script keeps that list. Give each PC its own token, so one PC can be revoked without
# touching the others.
#
# Prerequisites:
#   - Azure CLI, logged in (az login) with access to the subscription the relay was deployed to
#   - The relay deployed with ./infra/deploy.ps1
#
# Usage:
#   ./infra/relay-access.ps1 -Subscription <name or id> -List
#   ./infra/relay-access.ps1 -Subscription <name or id> -Grant laptop
#   ./infra/relay-access.ps1 -Subscription <name or id> -Revoke laptop
#
# -Grant prints the new token once. Only its hash is stored, so a lost token cannot be recovered: grant the name again
# to replace it, which also stops the old token working.
# -Grant and -Revoke restart the relay and wait until the previous replica has stopped, so the change is in force when the
# script finishes (usually one to two minutes). Connections open at that moment are dropped and the PCs that are still
# allowed reconnect by themselves.

[CmdletBinding(DefaultParameterSetName = "List")]
param(
	[Parameter(Mandatory = $true)]
	[string]$Subscription,
	[string]$ResourceGroup = "rg-copilot-satelite",
	[string]$NamePrefix = "satelite",

	[Parameter(ParameterSetName = "List")]
	[switch]$List,

	[Parameter(ParameterSetName = "Grant", Mandatory = $true)]
	[ValidatePattern('^[A-Za-z0-9._-]{1,64}$')]
	[string]$Grant,

	[Parameter(ParameterSetName = "Revoke", Mandatory = $true)]
	[ValidatePattern('^[A-Za-z0-9._-]{1,64}$')]
	[string]$Revoke
)

$ErrorActionPreference = "Stop"
$app = "$NamePrefix-relay"

# Run an az command against the chosen subscription and stop the script if it fails ($ErrorActionPreference does not cover native commands).
function Invoke-Az
{
	# Pass the arguments through and check the exit code
	$output = & az @args --subscription $Subscription
	if ($LASTEXITCODE -ne 0)
	{
		throw "az $($args -join ' ') failed with exit code $LASTEXITCODE"
	}
	return $output
}

# Read the relay's client list as a name-to-hash table.
function Get-Clients
{
	# Only hashes are stored, so this reveals no token
	$json = Invoke-Az containerapp secret show --name $app --resource-group $ResourceGroup --secret-name relay-clients --query value --output tsv
	$clients = [ordered]@{}
	if ($json)
	{
		$table = $json | ConvertFrom-Json -AsHashtable
		foreach ($name in ($table.Keys | Sort-Object))
		{
			$clients[$name] = $table[$name]
		}
	}
	return $clients
}

# Store the client list in the relay's secret, check it arrived intact, then restart the relay so it reads the new list.
function Set-Clients($clients)
{
	# Write the list in name order, the same order Get-Clients reads it back in.
	# On Windows az is a batch file, which drops bare double quotes from its arguments, so they are escaped.
	# Names are limited to characters cmd.exe treats as plain text, and the hashes are hex, so nothing else needs escaping.
	$sorted = [ordered]@{}
	foreach ($name in ($clients.Keys | Sort-Object))
	{
		$sorted[$name] = $clients[$name]
	}
	$json = if ($sorted.Count -eq 0) { "{}" } else { ConvertTo-Json -InputObject $sorted -Compress }
	$argument = if ($IsWindows) { $json.Replace('"', '\"') } else { $json }
	Invoke-Az containerapp secret set --name $app --resource-group $ResourceGroup --secrets "relay-clients=$argument" --output none | Out-Null

	# A quoting mistake would store a list the relay cannot read, so compare what was stored with what was meant
	$stored = Get-Clients
	$stored_json = if ($stored.Count -eq 0) { "{}" } else { ConvertTo-Json -InputObject $stored -Compress }
	if ($stored_json -ne $json)
	{
		throw "The relay's client list was not stored as intended. Check it with -List before relying on it."
	}

	# The relay reads the list when it starts, so restart the active revision
	$revision = Invoke-Az containerapp show --name $app --resource-group $ResourceGroup --query properties.latestRevisionName --output tsv
	$old_replicas = @(Get-RunningReplicas $revision)
	Invoke-Az containerapp revision restart --name $app --resource-group $ResourceGroup --revision $revision --output none | Out-Null

	# The restart starts a new replica before stopping the old one, and the old one keeps serving the previous list
	# until it stops (about a minute). Wait for that, so the change is in force when this script reports it.
	Write-Host "Waiting for the relay to restart with the new list..."
	$deadline = (Get-Date).AddMinutes(5)
	while (@(Get-RunningReplicas $revision | Where-Object { $old_replicas -contains $_ }).Count -ne 0)
	{
		if ((Get-Date) -gt $deadline)
		{
			throw "The relay's previous replica is still running after 5 minutes, so the old client list may still be in use. Check the app's replicas in the Azure portal."
		}
		Start-Sleep -Seconds 10
	}
}

# List the names of the revision's running replicas. A relay that has scaled to zero has none.
function Get-RunningReplicas([string]$revision)
{
	# Only running replicas serve requests, so stopped ones are ignored
	Invoke-Az containerapp replica list --name $app --resource-group $ResourceGroup --revision $revision --query "[?properties.runningState=='Running'].name" --output tsv
}

# Make a new random token: 256 bits, base64url so it can be typed into a header without escaping.
function New-Token
{
	# Use the OS cryptographic generator
	$bytes = [System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
	return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

# The hash the relay stores: lowercase hex SHA-256 of the token's UTF-8 bytes (see RelayAccess.Hash).
function Get-TokenHash([string]$token)
{
	# Hash the UTF-8 bytes
	$hash = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($token))
	return [Convert]::ToHexString($hash).ToLowerInvariant()
}

$clients = Get-Clients
switch ($PSCmdlet.ParameterSetName)
{
	"List"
	{
		# Names only; the hashes are of no use to a reader
		if ($clients.Count -eq 0)
		{
			Write-Host "No clients may use the relay."
		}
		foreach ($name in $clients.Keys)
		{
			Write-Host $name
		}
	}
	"Grant"
	{
		# Replacing an existing name invalidates its old token
		$replacing = $clients.Contains($Grant)
		$token = New-Token
		$clients[$Grant] = Get-TokenHash $token
		Set-Clients $clients

		$url = "wss://" + (Invoke-Az containerapp show --name $app --resource-group $ResourceGroup --query properties.configuration.ingress.fqdn --output tsv) + "/"
		Write-Host ($(if ($replacing) { "Replaced the token for '$Grant'. Its old token no longer works." } else { "Granted '$Grant'." })) -ForegroundColor Green
		Write-Host "`nEnter these in '$Grant''s tray menu under 'Relay settings…'. The token is shown only now." -ForegroundColor Cyan
		Write-Host "Relay URL: $url"
		Write-Host "Token:     $token"
	}
	"Revoke"
	{
		# Revoking a name that is not there is reported rather than treated as success, in case of a typo
		if (-not $clients.Contains($Revoke))
		{
			throw "'$Revoke' is not a client of this relay. Use -List to see the names."
		}
		$clients.Remove($Revoke)
		Set-Clients $clients
		Write-Host "Revoked '$Revoke'. Its token is refused from now on." -ForegroundColor Green
	}
	default
	{
		throw "Unknown action '$($PSCmdlet.ParameterSetName)'"
	}
}
