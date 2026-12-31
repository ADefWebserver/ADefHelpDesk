#Requires -Version 7
<#
.SYNOPSIS
Reads the state of a site and writes state.json: names, versions and counts, never values of secrets. Changes nothing on the site.
.DESCRIPTION
For a database on Azure SQL, a firewall rule for this computer exists while the script runs (-SqlResourceGroup).
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Subscription,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$SiteName,
    [string]$SqlResourceGroup = '',    # only for a database on Azure SQL
    [string]$OutFile = "TestResults/azure/$SiteName/state.json"
)
$ErrorActionPreference = 'Stop'    # the module's own setting does not reach this script
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
try {
    $sub = Resolve-Subscription $Subscription
    $path = Get-SitePath $sub $ResourceGroup $SiteName
    $site = Invoke-Arm $path
    $config = (Invoke-Arm "$path/config/web").properties
    $connection = Get-SiteConnection $path

    $texts = foreach ($f in Get-ChildItem "$PSScriptRoot/../../ADefHelpDeskWebApp/SystemFiles" -Filter *.txt) {
        $old = (git -C $PSScriptRoot show "v.05.00.00:ADefHelpDeskWebApp/SystemFiles/$($f.Name)" 2>$null) -join "`n"
        $now = Get-SiteFile $SiteName "SystemFiles/$($f.Name)"
        [ordered]@{ name = $f.Name; onSite = $null -ne $now; edited = [bool]($null -ne $now -and $old -and ($now -replace "`r").Trim() -ne $old.Trim()) }
    }
    $state = [ordered]@{
        site = $SiteName; readUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); running = $site.properties.state; runtime = $config.netFrameworkVersion
        alwaysOn = $config.alwaysOn; webSockets = $config.webSocketsEnabled; httpsOnly = $site.properties.httpsOnly
        appSettings = @((Get-SiteSettings $path appsettings).Keys | Sort-Object); connectionStrings = @((Get-SiteSettings $path connectionstrings).Keys | Sort-Object)
        connectionInFile = [bool](Get-FileConnection $SiteName); probe = (Get-SiteProbe $SiteName).State; texts = @($texts)
    }
    if ($connection) {
        $read = {
            $sql = @{ Connection = $connection }
            $state.database = [ordered]@{
                name = (Get-DatabaseName $connection); engineEdition = [int](Invoke-Sql @sql -Query "SELECT CAST(SERVERPROPERTY('EngineEdition') AS int) AS E").E
                version = (Invoke-Sql @sql -Query "IF OBJECT_ID('ADefHelpDesk_Version') IS NULL SELECT '00.00.00' AS V ELSE SELECT ISNULL(MAX(VersionNumber), '00.00.00') AS V FROM ADefHelpDesk_Version").V
                counts = (Get-RowCounts $sql)
            }
            if ($state.database.version -ne '00.00.00') {
                foreach ($r in (Invoke-Sql @sql -Query "SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings WHERE SettingName IN ('StorageFileType', 'FileUploadPath', 'NextGen:Enabled')")) { $state.database[$r.SettingName] = $r.SettingValue }
            }
        }
        if ($SqlResourceGroup) {
            $server = ((Get-DatabaseName $connection) -split '\.')[0]
            # Without the rule the database cannot be read, so -WhatIf leaves that part out
            if ($PSCmdlet.ShouldProcess($server, 'Add a firewall rule for this computer, read the database, remove the rule')) { Use-SqlFirewall $sub $SqlResourceGroup $server $read }
        }
        else { & $read }
    }
    if ($PSCmdlet.ShouldProcess($OutFile, 'Write the state')) {
        $null = New-Item -ItemType Directory -Force (Split-Path $OutFile)
        $state | ConvertTo-Json -Depth 6 | Set-Content $OutFile
        Write-Output "Wrote $OutFile"
    }
}
catch { Stop-WithCode 1 "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
