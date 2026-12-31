#Requires -Version 7
<#
.SYNOPSIS
Creates an empty, stopped, protected test site: plan, storage account, site and, if wanted, an empty database.
.DESCRIPTION
Exit codes: 0 done, 1 nothing changed, 2 failed after a change, 3 refused.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Subscription,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$SiteName,
    [Parameter(Mandatory)][string]$Location,
    [Parameter(Mandatory)][string[]]$AllowedIp,
    [Parameter(Mandatory)][datetime]$ExpiresOn,
    [string]$Runtime = 'v11.0',
    [string]$Sku = 'B1',
    [string]$SqlServer = ''    # creates this Azure SQL server when it is missing, and an empty database <site>-db on it
)
$ErrorActionPreference = 'Stop'    # the module's own setting does not reach this script
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
$changed = $false
try {
    $sub = Resolve-Subscription $Subscription
    $group = "/subscriptions/$sub/resourceGroups/$ResourceGroup"
    $site = Get-SitePath $sub $ResourceGroup $SiteName
    $tags = @{ purpose = 'test'; expires = $ExpiresOn.ToString('yyyy-MM-dd') }

    $existing = Invoke-Arm $group -ApiVersion '2021-04-01' -AllowMissing
    if ($existing -and $existing.PSObject.Properties['tags']?.Value.PSObject.Properties['purpose']?.Value -ne 'test') { Stop-WithCode 3 "Refused: resource group $ResourceGroup exists and is not marked purpose=test" }
    if (Invoke-Arm $site -AllowMissing) { Stop-WithCode 3 "Refused: site $SiteName exists already" }
    if ($SqlServer -and (Invoke-Arm "$group/providers/Microsoft.Sql/servers/$SqlServer/databases/$SiteName-db" -ApiVersion '2021-11-01' -AllowMissing)) { Stop-WithCode 3 "Refused: database $SiteName-db exists already on $SqlServer, and may hold data. Delete it or use another site name" }
    $account = ('st' + ($SiteName.ToLowerInvariant() -replace '[^a-z0-9]')).PadRight(24).Substring(0, 24).Trim()
    $problem = Get-StorageProblem "$group/providers/Microsoft.Storage/storageAccounts/$account" -Site $SiteName -AllowMissing
    if ($problem) { Stop-WithCode 3 "Refused: $problem" }
    if (-not $PSCmdlet.ShouldProcess("$ResourceGroup/$SiteName in $Location", "Create a $Sku test site")) { exit 0 }

    $changed = $true
    $null = Invoke-Arm $group -Method PUT -ApiVersion '2021-04-01' -Body @{ location = $Location; tags = $tags }

    $plan = "$group/providers/Microsoft.Web/serverfarms/$SiteName-plan"
    $null = Invoke-Arm $plan -Method PUT -Body @{ location = $Location; tags = $tags; sku = @{ name = $Sku; capacity = 1 }; properties = @{} }

    $storage = New-PrivateStorage $sub $ResourceGroup $account $Location -Site $SiteName

    # The restriction is part of the site from its first second. The SCM site uses the same rules
    $n = 100
    $rules = @($AllowedIp | ForEach-Object { @{ ipAddress = $(if ($_ -match '/') { $_ } else { "$_/32" }); action = 'Allow'; priority = $n; name = "allow$n" }; $n++ })
    $null = Invoke-Arm $site -Method PUT -Body @{ location = $Location; tags = $tags; properties = @{
            serverFarmId = $plan; httpsOnly = $true
            siteConfig = @{ netFrameworkVersion = $Runtime; alwaysOn = $true; webSocketsEnabled = $true; use32BitWorkerProcess = $false; minTlsVersion = '1.2'; ftpsState = 'Disabled'
                ipSecurityRestrictions = $rules; ipSecurityRestrictionsDefaultAction = 'Deny'; scmIpSecurityRestrictionsUseMain = $true } } }
    $null = Invoke-Arm "$site/stop" -Method POST

    if ($SqlServer) {
        New-SqlServer $sub $ResourceGroup $SqlServer $Location
        $db = "$SiteName-db"
        $null = Invoke-Arm "$group/providers/Microsoft.Sql/servers/$SqlServer/databases/$db" -Method PUT -ApiVersion '2021-11-01' -Body @{ location = $Location; tags = $tags; sku = @{ name = 'S0' }; properties = @{} }
        Use-SqlFirewall $sub $ResourceGroup $SqlServer {
            Set-SiteSettings $site connectionstrings @{ DefaultConnection = @{ value = (New-DatabaseUser $SqlServer $db); type = 'SQLAzure' } }
        }
    }
    Write-Output "Created $SiteName (stopped, $Runtime, $($AllowedIp.Count) allowed addresses). Storage account id: $storage"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
