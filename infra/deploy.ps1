#!/usr/bin/env pwsh
#Requires -Version 7
# Copilot Satelite — relay deployment.
#
# Prerequisites:
#   - Azure CLI, logged in (az login) with access to the target subscription
#
# Usage:
#   ./infra/deploy.ps1 -Subscription <name or id>
#   ./infra/deploy.ps1 -Subscription <name or id> -ResourceGroup rg-copilot-satelite -Location australiaeast -NamePrefix satelite -RelayTag latest
#
# Steps:
#   1. Create the resource group
#   2. Resolve the relay image's digest in GitHub Container Registry. The image is built and pushed by .github/workflows/relay-image.yml.
#   3. Read the existing list of authorized clients so a redeploy keeps it. A new relay starts with none and refuses everyone.
#   4. Deploy the resources (logs, Container Apps environment, relay Container App)
#   5. Print the relay URL. Grant each PC a token with ./infra/relay-access.ps1 -Grant <name>.

param(
	[Parameter(Mandatory = $true)]
	[string]$Subscription,
	[string]$ResourceGroup = "rg-copilot-satelite",
	[string]$Location = "australiaeast",
	[string]$NamePrefix = "satelite",
	[string]$RelayTag = "latest"
)

$ErrorActionPreference = "Stop"
$template = Join-Path $PSScriptRoot "main.bicep"
$relay_repository = "psryland/copilot-satelite-relay"

# Run an az command against the chosen subscription and stop the script if it fails ($ErrorActionPreference does not cover native commands).
# The subscription is passed explicitly so the machine-wide az default is never used or changed.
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

# Return the relay image reference pinned to the digest that $RelayTag currently names.
# Pinning by digest means a redeploy starts a new revision exactly when the image has changed.
function Resolve-RelayImage
{
	# GHCR issues anonymous pull tokens for public packages, so this needs no GitHub login
	$token = (Invoke-RestMethod -Uri "https://ghcr.io/token?scope=repository:$($relay_repository):pull").token
	$headers = @{
		Authorization = "Bearer $token"
		Accept = "application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json"
	}
	try
	{
		# The manifest's digest is returned in a response header
		$response = Invoke-WebRequest -Method Head -Uri "https://ghcr.io/v2/$relay_repository/manifests/$RelayTag" -Headers $headers
	}
	catch
	{
		throw "Relay image 'ghcr.io/$($relay_repository):$RelayTag' was not found. Run the 'Relay image' GitHub workflow, and make sure the package is public. ($_)"
	}
	$digest = @($response.Headers["Docker-Content-Digest"])[0]
	return "ghcr.io/$relay_repository@$digest"
}

# 1. Resource group
Write-Host "`n=== Copilot Satelite relay deployment ===" -ForegroundColor Cyan
Write-Host "Creating resource group '$ResourceGroup' in $Location..." -ForegroundColor Yellow
Invoke-Az group create --name $ResourceGroup --location $Location --output none | Out-Null

# 2. Relay image
$image = Resolve-RelayImage
Write-Host "Relay image: $image" -ForegroundColor Yellow

# Return the relay's current list of authorized clients, or "{}" when the relay does not exist yet.
# Only token hashes are stored in the list, so reading it reveals no client's token.
function Get-RelayClients
{
	# A missing app is expected on the first deployment, so do not stop the script
	$app = "$NamePrefix-relay"
	$exists = & az containerapp show --name $app --resource-group $ResourceGroup --subscription $Subscription --query name --output tsv 2>$null
	if ($LASTEXITCODE -ne 0 -or -not $exists)
	{
		return "{}"
	}
	$value = & az containerapp secret show --name $app --resource-group $ResourceGroup --secret-name relay-clients --subscription $Subscription --query value --output tsv 2>$null
	if ($LASTEXITCODE -ne 0 -or -not $value)
	{
		return "{}"
	}
	return $value
}

# 3. Authorized clients
$clients = Get-RelayClients
$count = @(($clients | ConvertFrom-Json -AsHashtable).Keys).Count
Write-Host "Keeping $count authorized client(s)" -ForegroundColor Yellow

# 4. Resources. Registering providers is idempotent and avoids first-use failures in new subscriptions.
Write-Host "Registering resource providers..." -ForegroundColor Yellow
foreach ($provider in @("Microsoft.App", "Microsoft.OperationalInsights"))
{
	Invoke-Az provider register --namespace $provider --wait --output none | Out-Null
}
Write-Host "Deploying resources..." -ForegroundColor Yellow

# The client list is JSON, which az.cmd cannot take reliably on its command line, so it goes in a parameters file
$parameters = New-TemporaryFile
try
{
	@{
		'$schema' = "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#"
		contentVersion = "1.0.0.0"
		parameters = @{ relay_clients = @{ value = $clients } }
	} | ConvertTo-Json -Depth 5 | Set-Content -Path $parameters -Encoding utf8
	$json = Invoke-Az deployment group create `
		--resource-group $ResourceGroup `
		--name "satelite" `
		--template-file $template `
		--parameters "@$parameters" `
		--parameters name_prefix=$NamePrefix location=$Location relay_image=$image `
		--query properties.outputs `
		--output json
}
finally
{
	Remove-Item $parameters -ErrorAction SilentlyContinue
}
$outputs = $json | Out-String | ConvertFrom-Json

# 5. Summary
Write-Host "`n=== Done ===" -ForegroundColor Green
Write-Host "Relay URL: $($outputs.relay_url.value)"
Write-Host "`nGrant each PC its own token with ./infra/relay-access.ps1 -Subscription '$Subscription' -Grant <name>," -ForegroundColor Cyan
Write-Host "then enter the URL and token in that PC's tray menu under 'Relay settings…'." -ForegroundColor Cyan
