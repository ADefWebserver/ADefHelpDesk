#Requires -Version 7
<#
.SYNOPSIS
Publishes the current commit and deploys it to an existing site. Keeps uploads, the connection string and edited email texts.
.DESCRIPTION
Exit codes: 0 done and verified, 1 nothing changed, 2 failed after a change, 3 refused.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Subscription,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$SiteName,
    [switch]$AdoptConnectionString,
    [ValidatePattern('^(/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft.Storage/storageAccounts/[^/]+)?$')][string]$LogStorageAccountId = '',
    [ValidatePattern('^([A-Za-z][A-Za-z0-9]*)?$')][string]$LogTablePrefix = '',
    [string]$ManifestPath = '',
    [switch]$AllowLive
)
$ErrorActionPreference = 'Stop'    # the module's own setting does not reach this script
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
$changed = $false; $temp = $null; $live = $false; $step = 'Safety checks'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
try {
    # Step 1
    $sub = Resolve-Subscription $Subscription
    $path = Get-SitePath $sub $ResourceGroup $SiteName
    $temp = Join-Path ([IO.Path]::GetTempPath()) "adhd-$(New-Guid)"; $null = New-Item -ItemType Directory $temp
    if (-not (Test-TestSite $path)) {
        $live = $true
        if (-not $AllowLive) { Stop-WithCode 3 "Refused: $SiteName has no tag purpose=test. Use -AllowLive and -ManifestPath for a live site" }
        if (-not $ManifestPath) { Stop-WithCode 3 'Refused: -AllowLive needs -ManifestPath' }
        $m = Get-Content $ManifestPath -Raw | ConvertFrom-Json
        if ($m.site -ne $SiteName) { Stop-WithCode 3 "Refused: the manifest is of another site" }
        if (-not $m.siteStopped) { Stop-WithCode 3 'Refused: the backup was taken while the site was running' }
        if (([DateTime]::UtcNow - ([DateTime]$m.takenUtc).ToUniversalTime()).TotalHours -gt 4) { Stop-WithCode 3 'Refused: the backup is older than 4 hours' }
        if (-not $m.PSObject.Properties['stoppedUtc']?.Value) { Stop-WithCode 3 'Refused: the manifest does not say when the site was stopped. Make a new backup' }
        $ran = Get-RunSinceStop $sub $path $m.stoppedUtc $m.siteModifiedUtc
        if ($ran) { Stop-WithCode 3 "Refused: $ran" }
        try { Get-BackupFiles $m "$temp/backup" (Get-StorageConnection "/subscriptions/$sub/resourceGroups/$($m.backupGroup)/providers/Microsoft.Storage/storageAccounts/$($m.storageAccount)") } catch { Stop-WithCode 3 "Refused: $($_.Exception.Message)" }
    }
    $settings = Get-SiteSettings $path appsettings
    if ($settings['WEBSITE_RUN_FROM_PACKAGE']) { Stop-WithCode 3 'Refused: WEBSITE_RUN_FROM_PACKAGE is set, so the site folder is read-only' }
    # Azure refuses a package while the site is linked to a branch (sites made with Deploy to Azure)
    $source = (Invoke-Arm "$path/config/web").properties.scmType
    if ($source -and $source -notin 'None', 'OneDeploy', 'ZipDeploy') { Stop-WithCode 3 "Refused: the site is linked to source control ($source). Use Sync in the Deployment Center, or disconnect it first" }
    $inService = (Get-SiteSettings $path connectionstrings)['DefaultConnection']
    $adopt = ''
    if (-not $inService) {
        if ($AdoptConnectionString) { $adopt = Get-FileConnection $SiteName }
        if (-not $adopt) { Stop-WithCode 3 'Refused: DefaultConnection is not set in App Service. Use -AdoptConnectionString to take it from the site''s appsettings.json' }
    }
    if (git -C $root status --porcelain --untracked-files=no) { Stop-WithCode 3 'Refused: there are changes that are not committed' }
    if (git -C $root status --porcelain -- ADefHelpDeskWebApp AdefHelpDesk.ServiceDefaults) { Stop-WithCode 3 'Refused: there are new files in the app that are not committed' }
    if (-not (git -C $root branch -r --contains HEAD)) { Stop-WithCode 3 'Refused: this commit is not on GitHub' }
    # Read before anything is changed: a wrong id must not leave a stopped site
    $logConnection = if ($LogStorageAccountId) { Get-StorageConnection $LogStorageAccountId } else { '' }
    if (-not $PSCmdlet.ShouldProcess($SiteName, "Deploy commit $(git -C $root rev-parse --short HEAD)")) { exit 0 }

    $step = 'Publish'
    $log = dotnet publish "$root/ADefHelpDeskWebApp/ADefHelpDeskWebApp.csproj" -c Release -o "$temp/app" -nologo 2>&1
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: $(($log | Select-Object -Last 10) -join "`n")" }
    [IO.Compression.ZipFile]::CreateFromDirectory("$temp/app", "$temp/app.zip")

    $step = 'Save edited texts'
    $keep = @{}; $privacyEdited = $false
    foreach ($f in Get-ChildItem "$temp/app/SystemFiles" -Filter *.txt) {
        $old = (git -C $root show "v.05.00.00:ADefHelpDeskWebApp/SystemFiles/$($f.Name)" 2>$null) -join "`n"
        $now = Get-SiteFile $SiteName "SystemFiles/$($f.Name)"
        $norm = { ($args[0] -replace "`r").Trim() }
        if ($null -eq $now -or (& $norm $now) -eq (& $norm (Get-Content $f -Raw)) -or ($old -and (& $norm $now) -eq (& $norm $old))) { continue }
        if ($f.Name -like 'PrivacyStatement*') { $privacyEdited = $true } else { $keep[$f.Name] = $now }
    }

    # Publishing takes minutes: look again right before the first change
    if ($live) { $ran = Get-RunSinceStop $sub $path $m.stoppedUtc $m.siteModifiedUtc; if ($ran) { Stop-WithCode 3 "Refused: $ran" } }
    $changed = $true; $step = 'Stop'
    $null = Invoke-Arm "$path/stop" -Method POST
    $step = 'Configuration'
    $cs = @{}
    if ($adopt) { $cs.DefaultConnection = @{ value = $adopt; type = 'SQLAzure' } }
    if ($logConnection) { $cs.LogTables = @{ value = $logConnection; type = 'Custom' } }
    if ($cs.Count) { Set-SiteSettings $path connectionstrings $cs }
    if ($LogTablePrefix) { Set-SiteSettings $path appsettings @{ LogTablePrefix = $LogTablePrefix } }
    $null = Invoke-Arm "$path/config/web" -Method PATCH -Body @{ properties = @{ netFrameworkVersion = 'v11.0' } }

    $step = 'Deploy'
    $null = Invoke-Az webapp, deploy, '--subscription', $sub, '-g', $ResourceGroup, '-n', $SiteName, '--type', 'zip', '--clean', 'false', '--restart', 'false', '--src-path', "$temp/app.zip"
    $step = 'Put edited texts back'
    foreach ($n in $keep.Keys) { $null = Invoke-Kudu $SiteName "vfs/site/wwwroot/SystemFiles/$n" -Method PUT -Body ([Text.Encoding]::UTF8.GetBytes($keep[$n])) }
    if ($privacyEdited) { Write-Warning 'PrivacyStatement.txt was edited on the site and is now the text of version 6. The owner must add the changes by hand' }

    $step = 'Start'
    $null = Invoke-Arm "$path/start" -Method POST
    $p = Wait-SiteProbe $SiteName 'version 6, not finished', 'version 6, ready'
    Write-Output "Deployed. $($keep.Count) edited texts put back. The site answers: $($p.State)"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "Failed in step '$step': $($_.Exception.Message)`n$($_.ScriptStackTrace)" }
finally { if ($temp -and (Test-Path $temp)) { Remove-Item $temp -Recurse -Force } }
