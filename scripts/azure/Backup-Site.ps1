#Requires -Version 7
<#
.SYNOPSIS
Backs up a site: database (.bacpac), files, attachments, configuration. Proves the .bacpac by importing it as a database copy.
.DESCRIPTION
The live site is only read, unless -StopSite is given. Creates the backup resource group, its private storage account and its
Azure SQL server when they are missing. An existing storage account must have public blob access turned off. Uploads are saved from
every folder below C:\home that attachments use. Any other folder is refused, unless -IgnoreUploadFolder names it. The local working files hold secrets and are deleted at the end; manifest.json stays.
Needs sqlpackage. Exit codes: 0 done and verified, 1 nothing changed, 2 failed after a change, 3 refused.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Subscription,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$SiteName,
    [Parameter(Mandatory)][string]$BackupResourceGroup,
    [Parameter(Mandatory)][string]$BackupStorageAccount,
    [Parameter(Mandatory)][string]$BackupSqlServer,
    [string]$Location = 'westus3',
    [string]$Container = 'adefhelpdesk-backup',
    [string]$SqlResourceGroup = '',    # when the site's own database is on Azure SQL: the group of that server
    [string]$SqlPackage = 'sqlpackage',
    [string[]]$IgnoreUploadFolder = @(),    # upload folders that cannot be saved, or are gone. The owner accepts that their files are not in the backup
    [switch]$StopSite
)
$ErrorActionPreference = 'Stop'    # the module's own setting does not reach this script
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
$changed = $false; $work = $null
try {
    $sub = Resolve-Subscription $Subscription
    $path = Get-SitePath $sub $ResourceGroup $SiteName
    $site = Invoke-Arm $path
    try { $connection = Get-SiteConnection $path } catch { Stop-WithCode 3 "Refused: $($_.Exception.Message)" }
    if (-not $connection) { Stop-WithCode 3 'Refused: the site has no DefaultConnection, neither in App Service nor in appsettings.json' }
    # Refused now, not after the site is stopped
    try { $null = ConvertTo-ResponseLine SourcePassword ([System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)).Password } catch { Stop-WithCode 3 "Refused: $($_.Exception.Message)" }
    if (-not (Get-Command $SqlPackage -ErrorAction SilentlyContinue)) { Stop-WithCode 3 'Refused: sqlpackage was not found' }
    $group = "/subscriptions/$sub/resourceGroups/$BackupResourceGroup"
    $problem = Get-StorageProblem "$group/providers/Microsoft.Storage/storageAccounts/$BackupStorageAccount" -AllowMissing
    if ($problem) { Stop-WithCode 3 "Refused: $problem" }
    if (-not $PSCmdlet.ShouldProcess($SiteName, $(if ($StopSite) { 'Stop and back up' } else { 'Back up' }))) { exit 0 }

    $sql = @{ Connection = $connection }
    $readSettings = {
        $script:settings = @{ StorageFileType = ''; FileUploadPath = ''; AzureStorageConnection = '' }
        foreach ($r in (Invoke-Sql @sql -Query "SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings WHERE SettingName IN ('StorageFileType', 'FileUploadPath', 'AzureStorageConnection')")) { $script:settings[$r.SettingName] = [string]$r.SettingValue }
        # The app opens an attachment at its own path, not at the folder that is set now. In Azure Storage it uses only the name
        $script:used = @(if ($settings['StorageFileType'] -ne 'AzureStorage') { Invoke-Sql @sql -Query "SELECT DISTINCT ISNULL(AttachmentPath, '') AS P FROM ADefHelpDesk_Attachments WHERE ISNULL(AttachmentPath, '') <> '[Azure Storage]'" | ForEach-Object { [string]$_.P } })
    }
    # Upload folders to save. Refuses before the site is stopped
    $plan = {
        $script:folders = @(); $bad = @()
        foreach ($p in $used) {
            $f = Resolve-UploadFolder $p
            if ($p.TrimEnd('\', '/') -in @($IgnoreUploadFolder | ForEach-Object { $_.TrimEnd('\', '/') })) { continue }
            if ($f.Kind -eq 'unsupported') { $bad += "'$p' is not a folder below C:\home" }
            elseif (-not (Test-SiteFolder $SiteName $f.Folder)) { $bad += "'$p' does not exist on the site" }
            else { $script:folders += $f }
        }
        # Files in the folder that is set now but that no attachment uses are saved too, when that is possible
        $f = Resolve-UploadFolder $settings['FileUploadPath']
        if ($f.Kind -ne 'unsupported' -and $f.Folder -notin @($folders | ForEach-Object Folder) -and (Test-SiteFolder $SiteName $f.Folder)) { $script:folders += $f }
        $script:folders = @($folders | Sort-Object Folder -Unique)
        if ($bad) { "attachments are in folders that cannot be saved: $($bad -join '; '). To go on without their files, the owner names these folders with -IgnoreUploadFolder" }
    }
    if ($SqlResourceGroup) { Use-SqlFirewall $sub $SqlResourceGroup ((Get-DatabaseName $connection) -split '\.')[0] $readSettings } else { & $readSettings }
    $problem = & $plan
    if ($problem) { Stop-WithCode 3 "Refused: $problem" }

    $changed = $true
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmm')
    $out = Join-Path (Get-Location) "TestResults/azure/$SiteName/backup-$stamp"; $work = "$out/work"
    $null = New-Item -ItemType Directory -Force $work
    if ($StopSite) { $null = Invoke-Arm "$path/stop" -Method POST; $site = Invoke-Arm $path; if ($site.properties.state -ne 'Stopped') { throw 'The site did not stop' }; Start-Sleep 5 }
    # Deploy-Package.ps1 uses both to prove that the site did not run after the backup
    $stopped = $site.properties.state -eq 'Stopped'; $stoppedUtc = [DateTime]::UtcNow; $modifiedUtc = Get-SiteModified $path

    if (-not (Invoke-Arm $group -ApiVersion '2021-04-01' -AllowMissing)) { $null = Invoke-Arm $group -Method PUT -ApiVersion '2021-04-01' -Body @{ location = $Location; tags = @{ purpose = 'backup' } } }
    $storageId = New-PrivateStorage $sub $BackupResourceGroup $BackupStorageAccount $Location
    $storage = Get-StorageConnection $storageId
    New-SqlServer $sub $BackupResourceGroup $BackupSqlServer $Location

    # Database first, so that every attachment in it has a file
    $export = {
        & $readSettings
        $script:version = (Invoke-Sql @sql -Query 'SELECT MAX(VersionNumber) AS V FROM ADefHelpDesk_Version').V
        $script:live = Get-RowCounts $sql
        $b = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)
        $run = Invoke-SqlPackage $SqlPackage -SecretName SourcePassword -Secret $b.Password -Arguments /Action:Export, "/TargetFile:$work/database.bacpac", "/SourceServerName:$($b.DataSource)", "/SourceDatabaseName:$($b.InitialCatalog)", "/SourceUser:$($b.UserID)", /SourceTrustServerCertificate:True, /p:VerifyExtraction=False
        if ($run.Code -ne 0) { throw "sqlpackage export failed: $($run.Log.Replace($b.UserID, '<login>'))" }
    }
    if ($SqlResourceGroup) { Use-SqlFirewall $sub $SqlResourceGroup ((Get-DatabaseName $connection) -split '\.')[0] $export } else { & $export }
    $problem = & $plan    # an upload may have added a folder since the first look
    if ($problem) { throw $problem }

    # The copy proves the .bacpac and is the way back
    $copy = "$(([System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)).InitialCatalog)-pre6-$stamp"
    $null = New-Item -ItemType Directory "$work/import"
    Copy-Item "$work/database.bacpac" "$work/import/database.bacpac"
    Remove-BacpacLogins "$work/import/database.bacpac"
    Use-SqlFirewall $sub $BackupResourceGroup $BackupSqlServer {
        $run = Invoke-SqlPackage $SqlPackage -SecretName AccessToken -Secret (Get-Token 'https://database.windows.net/') -Arguments /Action:Import, "/SourceFile:$work/import/database.bacpac", "/TargetServerName:$BackupSqlServer.database.windows.net", "/TargetDatabaseName:$copy", /p:DatabaseEdition=Standard, /p:DatabaseServiceObjective=S0
        if ($run.Code -ne 0) { throw "sqlpackage import failed: $(($run.Log -split "`n" | Select-Object -Last 15) -join "`n")" }
        $script:counts = Get-RowCounts @{ Server = $BackupSqlServer; Database = $copy }
    }
    $diff = @(Compare-Counts $live $counts)
    if ($diff -and $stopped) { throw "The copy differs from the live database: $($diff -join '; ')" }
    if ($diff) { Write-Warning "The live database changed during the backup: $($diff -join '; ')" }

    # Files, attachments, configuration. An upload after this moment may be missing in the archives. The margin is for clocks that differ
    $filesUtc = [DateTime]::UtcNow.AddMinutes(-5)
    Invoke-Kudu $SiteName 'zip/site/wwwroot/' -OutFile "$work/wwwroot.zip"
    $uploads = @(); $n = 0
    foreach ($f in $folders) {
        $file = ''
        if ($f.Kind -eq 'home') { $n++; $file = "uploads-$n.zip"; Invoke-Kudu $SiteName "zip/$(ConvertTo-KuduPath $f.Folder)/" -OutFile "$work/$file" }
        $uploads += [ordered]@{ folder = $f.Folder; file = $file }    # no file: it is in wwwroot.zip
    }
    $blobs = 0
    if ($settings['StorageFileType'] -eq 'AzureStorage' -and $settings['AzureStorageConnection']) {
        $null = New-Item -ItemType Directory -Force "$work/attachments"
        Use-Storage $settings['AzureStorageConnection'] {
            if ((Invoke-Az storage, container, exists, '-n', 'adefhelpdesk-files').exists) { $null = Invoke-Az storage, blob, 'download-batch', '-s', 'adefhelpdesk-files', '-d', "$work/attachments" }
        }
        $blobs = @(Get-ChildItem "$work/attachments" -Recurse -File).Count
        if ($blobs) { Compress-Archive "$work/attachments/*" "$work/attachments.zip" }
    }
    [ordered]@{ site = $site.properties.defaultHostName; httpsOnly = $site.properties.httpsOnly; web = (Invoke-Arm "$path/config/web").properties
        appSettings = (Get-SiteSettings $path appsettings); connectionStrings = (Get-SiteSettings $path connectionstrings) } | ConvertTo-Json -Depth 10 | Set-Content "$work/config.json"

    $names = @(Get-ChildItem $work -File | Select-Object -ExpandProperty Name)
    $manifest = [ordered]@{
        site = $SiteName; takenUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); siteStopped = $stopped; stoppedUtc = $(if ($stopped) { $stoppedUtc.ToString('o') } else { '' }); filesUtc = $filesUtc.ToString('o'); siteModifiedUtc = $modifiedUtc.ToString('o'); runtime = (Invoke-Arm "$path/config/web").properties.netFrameworkVersion
        databaseVersion = $version; databaseServer = $BackupSqlServer; databaseCopy = $copy; storageFileType = $settings['StorageFileType']; fileUploadPath = $settings['FileUploadPath']; attachmentFiles = $blobs
        uploadFolders = $uploads; ignoredUploadFolders = $IgnoreUploadFolder
        backupGroup = $BackupResourceGroup; storageAccount = $BackupStorageAccount; container = $Container; folder = "$SiteName/$stamp"
        files = @($names | ForEach-Object { [ordered]@{ name = $_; bytes = (Get-Item "$work/$_").Length; sha256 = (Get-FileHash "$work/$_" -Algorithm SHA256).Hash } }); counts = $counts
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content "$out/manifest.json"
    Use-Storage $storage {
        $null = Invoke-Az storage, container, create, '-n', $Container
        foreach ($n in $names) { $null = Invoke-Az storage, blob, upload, '-c', $Container, '-n', "$SiteName/$stamp/$n", '-f', "$work/$n" }
        $null = Invoke-Az storage, blob, upload, '-c', $Container, '-n', "$SiteName/$stamp/manifest.json", '-f', "$out/manifest.json"
    }
    # Read everything back once
    Get-BackupFiles ($manifest | ConvertTo-Json -Depth 6 | ConvertFrom-Json) "$work/check" $storage
    if ($stopped) { $ran = Get-RunSinceStop $sub $path $stoppedUtc $modifiedUtc; if ($ran) { throw "The backup is not safe to upgrade from: $ran" } }
    if ($IgnoreUploadFolder) { Write-Warning "Not in the backup: the files in $($IgnoreUploadFolder -join ', ')" }
    Write-Output "Backup complete and verified: $out/manifest.json"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
finally { if ($work -and (Test-Path $work)) { Remove-Item $work -Recurse -Force } }
