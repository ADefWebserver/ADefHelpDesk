#Requires -Version 7
<#
.SYNOPSIS
Backs up a site: database (.bacpac), files, attachments, configuration. Proves the .bacpac by importing it as a database copy.
.DESCRIPTION
The live site is only read, unless -StopSite is given. Creates the backup resource group, its private storage account and its
Azure SQL server when they are missing. The local working files hold secrets and are deleted at the end; manifest.json stays.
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
    [switch]$StopSite
)
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
$changed = $false; $work = $null
try {
    $sub = Resolve-Subscription $Subscription
    $path = Get-SitePath $sub $ResourceGroup $SiteName
    $site = Invoke-Arm $path
    $connection = Get-SiteConnection $path
    if (-not $connection) { Stop-WithCode 3 'Refused: the site has no DefaultConnection, neither in App Service nor in appsettings.json' }
    if (-not (Get-Command $SqlPackage -ErrorAction SilentlyContinue)) { Stop-WithCode 3 'Refused: sqlpackage was not found' }
    if (-not $PSCmdlet.ShouldProcess($SiteName, $(if ($StopSite) { 'Stop and back up' } else { 'Back up' }))) { exit 0 }

    $changed = $true
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmm')
    $out = Join-Path (Get-Location) "TestResults/azure/$SiteName/backup-$stamp"; $work = "$out/work"
    $null = New-Item -ItemType Directory -Force $work
    if ($StopSite) { $null = Invoke-Arm "$path/stop" -Method POST; $site = Invoke-Arm $path; if ($site.properties.state -ne 'Stopped') { throw 'The site did not stop' } }

    $group = "/subscriptions/$sub/resourceGroups/$BackupResourceGroup"
    if (-not (Invoke-Arm $group -ApiVersion '2021-04-01' -AllowMissing)) { $null = Invoke-Arm $group -Method PUT -ApiVersion '2021-04-01' -Body @{ location = $Location; tags = @{ purpose = 'backup' } } }
    $storageId = New-PrivateStorage $sub $BackupResourceGroup $BackupStorageAccount $Location
    $storage = Get-StorageConnection $storageId
    New-SqlServer $sub $BackupResourceGroup $BackupSqlServer $Location

    # Database first, so that every attachment in it has a file
    $sql = @{ Connection = $connection }
    $export = {
        $script:settings = @{}
        foreach ($r in (Invoke-Sql @sql -Query "SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings WHERE SettingName IN ('StorageFileType', 'FileUploadPath', 'AzureStorageConnection')")) { $script:settings[$r.SettingName] = [string]$r.SettingValue }
        $script:version = (Invoke-Sql @sql -Query 'SELECT MAX(VersionNumber) AS V FROM ADefHelpDesk_Version').V
        $script:live = Get-RowCounts $sql
        $b = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)
        $log = & $SqlPackage /Action:Export "/TargetFile:$work/database.bacpac" "/SourceServerName:$($b.DataSource)" "/SourceDatabaseName:$($b.InitialCatalog)" "/SourceUser:$($b.UserID)" "/SourcePassword:$($b.Password)" /SourceTrustServerCertificate:True /p:VerifyExtraction=False 2>&1
        if ($LASTEXITCODE -ne 0) { throw "sqlpackage export failed: $((($log | Out-String).Replace($b.Password, '***').Replace($b.UserID, '<login>')).Trim())" }
    }
    if ($SqlResourceGroup) { Use-SqlFirewall $sub $SqlResourceGroup ((Get-DatabaseName $connection) -split '\.')[0] $export } else { & $export }

    # The copy proves the .bacpac and is the way back
    $copy = "$(([System.Data.SqlClient.SqlConnectionStringBuilder]::new($connection)).InitialCatalog)-pre6-$stamp"
    $null = New-Item -ItemType Directory "$work/import"
    Copy-Item "$work/database.bacpac" "$work/import/database.bacpac"
    Remove-BacpacLogins "$work/import/database.bacpac"
    Use-SqlFirewall $sub $BackupResourceGroup $BackupSqlServer {
        $log = & $SqlPackage /Action:Import "/SourceFile:$work/import/database.bacpac" "/TargetServerName:$BackupSqlServer.database.windows.net" "/TargetDatabaseName:$copy" "/AccessToken:$(Get-Token 'https://database.windows.net/')" /p:DatabaseEdition=Standard /p:DatabaseServiceObjective=S0 2>&1
        if ($LASTEXITCODE -ne 0) { throw "sqlpackage import failed: $(($log | Select-Object -Last 15 | Out-String).Trim())" }
        $script:counts = Get-RowCounts @{ Server = $BackupSqlServer; Database = $copy }
    }
    $diff = @(Compare-Counts $live $counts)
    if ($diff -and $StopSite) { throw "The copy differs from the live database: $($diff -join '; ')" }
    if ($diff) { Write-Warning "The live database changed during the backup: $($diff -join '; ')" }

    # Files, attachments, configuration
    Invoke-Kudu $SiteName 'zip/site/wwwroot/' -OutFile "$work/wwwroot.zip"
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
        site = $SiteName; takenUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); siteStopped = $site.properties.state -eq 'Stopped'; runtime = (Invoke-Arm "$path/config/web").properties.netFrameworkVersion
        databaseVersion = $version; databaseServer = $BackupSqlServer; databaseCopy = $copy; storageFileType = $settings['StorageFileType']; fileUploadPath = $settings['FileUploadPath']; attachmentFiles = $blobs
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
    Write-Output "Backup complete and verified: $out/manifest.json"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
finally { if ($work -and (Test-Path $work)) { Remove-Item $work -Recurse -Force } }
