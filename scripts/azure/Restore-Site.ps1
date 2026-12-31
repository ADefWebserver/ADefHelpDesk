#Requires -Version 7
<#
.SYNOPSIS
Restores a backup: as a harmless clone on a test site (-CloneDatabase), or on the site it was taken from (going back).
.DESCRIPTION
The site gets a new database, made from the database copy of the backup, which stays unchanged. A clone uses only its own storage
account, for attachments and logs: one with the tag site=<clone site>, as New-TestSite.ps1 makes it. Going back also puts back the
saved App Service settings and the attachments that are missing. Files that are newer than the backup are kept.
Exit codes: 0 done and verified, 1 nothing changed, 2 failed after a change, 3 refused.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Subscription,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$SiteName,
    [Parameter(Mandatory)][string]$ManifestPath,
    [string]$CloneDatabase = '',
    [string]$OwnerMailbox = '',
    [string]$OwnerDomain = '',
    [ValidatePattern('^(/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft.Storage/storageAccounts/[^/]+)?$')][string]$CloneStorageAccountId = '',
    [switch]$SkipAttachments,    # going back without the attachments in Azure Storage, when their storage cannot be reached
    [switch]$AllowLive
)
$ErrorActionPreference = 'Stop'    # the module's own setting does not reach this script
Import-Module "$PSScriptRoot/AzureSite.psm1" -Force
$changed = $false; $temp = $null
try {
    $sub = Resolve-Subscription $Subscription
    $path = Get-SitePath $sub $ResourceGroup $SiteName
    $m = Get-Content $ManifestPath -Raw | ConvertFrom-Json
    $same = $m.site -eq $SiteName
    $clone = [bool]$CloneDatabase
    if ($clone) {
        if ($same) { Stop-WithCode 3 'Refused: a clone cannot replace the site of the backup' }
        if (-not (Test-TestSite $path)) { Stop-WithCode 3 "Refused: $SiteName has no tag purpose=test" }
        if (-not $OwnerMailbox -or -not $OwnerDomain) { Stop-WithCode 3 'Refused: -CloneDatabase needs -OwnerMailbox and -OwnerDomain' }
        if (-not $CloneStorageAccountId) { Stop-WithCode 3 'Refused: -CloneDatabase needs -CloneStorageAccountId, the storage account of this clone. New-TestSite.ps1 shows it' }
        if ($CloneDatabase -eq $m.databaseCopy) { Stop-WithCode 3 'Refused: the clone needs a database of its own' }
    }
    else {
        if (-not $same) { Stop-WithCode 3 'Refused: the manifest is of another site. Use -CloneDatabase for a clone' }
        if (-not $AllowLive) { Stop-WithCode 3 'Refused: going back needs -AllowLive' }
    }
    if ($clone) {
        $problem = Get-StorageProblem $CloneStorageAccountId -Site $SiteName
        if ($problem) { Stop-WithCode 3 "Refused: $problem" }
    }
    $problem = Get-DeployProblem $path (Get-SiteSettings $path appsettings)
    if ($problem) { Stop-WithCode 3 "Refused: $problem" }
    if (-not $PSCmdlet.ShouldProcess($SiteName, $(if ($clone) { 'Restore as a clone' } else { 'Go back to the backup' }))) { exit 0 }

    # Read and check everything before the site is stopped
    $temp = Join-Path ([IO.Path]::GetTempPath()) "adhd-$(New-Guid)"; $null = New-Item -ItemType Directory $temp
    $storage = Get-StorageConnection "/subscriptions/$sub/resourceGroups/$($m.backupGroup)/providers/Microsoft.Storage/storageAccounts/$($m.storageAccount)"
    Get-BackupFiles $m "$temp/b" $storage
    $saved = Get-Content "$temp/b/config.json" -Raw | ConvertFrom-Json -AsHashtable
    $counts = [ordered]@{}; $m.counts.PSObject.Properties | ForEach-Object { $counts[$_.Name] = $_.Value }
    $server = $m.databaseServer
    $script:from = @{ AzureStorageConnection = ''; LogStorageConnection = '' }
    Use-SqlFirewall $sub $m.backupGroup $server {
        $sql = @{ Server = $server; Database = $m.databaseCopy }
        $diff = @(Compare-Counts $counts (Get-RowCounts $sql))
        if ($diff) { throw "The database copy does not match the manifest: $($diff -join '; ')" }
        foreach ($r in (Invoke-Sql @sql -Query "SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings WHERE SettingName IN ('AzureStorageConnection', 'LogStorageConnection')")) { $script:from[$r.SettingName] = [string]$r.SettingValue }
    }

    # The app's own settings files: the root of the package, except files that hold no settings
    $settingsFiles = 'appsettings(\.[^/]+)?\.json|web\.config'
    $readPackage = {
        $z = [IO.Compression.ZipFile]::OpenRead("$temp/b/wwwroot.zip")
        try { foreach ($e in $z.Entries) { if ($e.FullName -match "^($settingsFiles)$") { $r = [IO.StreamReader]::new($e.Open()); $r.ReadToEnd(); $r.Dispose() } } } finally { $z.Dispose() }
    }
    # What the backup holds must not stop the deployment, or win over the new connection string. Checked before the site is stopped
    $zip = [IO.Compression.ZipFile]::Open("$temp/b/wwwroot.zip", 'Update')
    try {
        $entry = $zip.Entries | Where-Object FullName -eq 'web.config' | Select-Object -First 1; $text = ''    # any case, as in IIS
        if ($entry) { $r = [IO.StreamReader]::new($entry.Open()); $text = $r.ReadToEnd(); $r.Dispose() }
        if ($clone) {
            if ($entry) { $text = Protect-WebConfig $text; $entry.Delete(); $w = [IO.StreamWriter]::new($zip.CreateEntry('web.config').Open()); $w.Write($text); $w.Dispose() }
        }
        else {
            $problem = Get-DeployProblem $path $saved.appSettings
            if ($problem) { Stop-WithCode 3 "Refused: in the settings of the backup, $problem" }
            $other = @(@($saved.appSettings.Keys) + @((Get-WebConfigVariables $text).Keys) | Where-Object { $_ -and (Test-ConnectionName $_) })
            if ($other) { Stop-WithCode 3 "Refused: in the backup, $($other -join ' and ') would win over the connection string of the restored database" }
        }
    }
    finally { $zip.Dispose() }
    if ($clone) {
        $ownStorage = Get-StorageConnection $CloneStorageAccountId
        $ownName = ($CloneStorageAccountId -split '/')[-1].ToLowerInvariant()
        $texts = @($from.Values) + @($saved.appSettings.Values) + @($saved.connectionStrings.Values | ForEach-Object { $_.value }) + @(& $readPackage)
        if ($ownName -in (@(Get-AccountNames $texts) + $m.storageAccount)) { Stop-WithCode 3 "Refused: the backup or the site it was taken from uses storage account $ownName" }
    }
    $restoreBlobs = Test-Path "$temp/b/attachments.zip"
    if ($restoreBlobs) { Expand-Archive "$temp/b/attachments.zip" "$temp/attachments" }
    # The names in the attachment container, or nothing when there is no container yet
    $listBlobs = {
        if ((Invoke-Az storage, container, exists, '-n', 'adefhelpdesk-files').exists) { Invoke-Az storage, blob, list, '-c', 'adefhelpdesk-files', '--num-results', '*', '--query', '[].name' }
    }
    if ($restoreBlobs -and -not $clone) {
        if ($SkipAttachments) { $restoreBlobs = $false; Write-Warning 'The attachments in Azure Storage are not put back' }
        else {
            try { $null = Use-Storage $from.AzureStorageConnection $listBlobs }
            catch { throw "The attachment storage cannot be read with the key in the backup. Correct that, or use -SkipAttachments to go back without them. $($_.Exception.Message)" }
        }
    }

    $changed = $true
    $null = Invoke-Arm "$path/stop" -Method POST
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
    if (-not $clone) {
        # The settings of now are replaced below: keep them in the backup
        $current = [ordered]@{ httpsOnly = (Invoke-Arm $path).properties.httpsOnly; web = (Invoke-Arm "$path/config/web").properties; appSettings = (Get-SiteSettings $path appsettings); connectionStrings = (Get-SiteSettings $path connectionstrings) }
        $current | ConvertTo-Json -Depth 10 | Set-Content "$temp/before.json"
        Use-Storage $storage { $null = Invoke-Az storage, blob, upload, '-c', $m.container, '-n', "$($m.folder)/config-before-restore-$stamp.json", '-f', "$temp/before.json" }
    }
    # Always a new database: the copy of the backup stays as it is, so the same manifest can be used again
    $database = if ($clone) { $CloneDatabase } else { "$($m.databaseCopy)-back-$stamp" }
    $null = Invoke-Az sql, db, copy, '--subscription', $sub, '-g', $m.backupGroup, '-s', $server, '-n', $m.databaseCopy, '--dest-name', $database

    if ($clone) {
        Use-Storage $ownStorage {
            $null = Invoke-Az storage, container, create, '-n', 'adefhelpdesk-files', '--public-access', 'off'
            # Create does not change a container that exists
            $null = Invoke-Az storage, container, 'set-permission', '-n', 'adefhelpdesk-files', '--public-access', 'off'
            if ($restoreBlobs) { $null = Invoke-Az storage, blob, 'upload-batch', '-s', "$temp/attachments", '-d', 'adefhelpdesk-files', '--overwrite' }
        }
    }
    elseif ($restoreBlobs) {
        # Going back: only what is missing. A file that is there now may be newer
        Use-Storage $from.AzureStorageConnection {
            $there = [System.Collections.Generic.HashSet[string]]::new([string[]]@(& $listBlobs))
            $root = (Resolve-Path "$temp/attachments").Path
            $script:missing = 0
            foreach ($f in Get-ChildItem $root -Recurse -File) {
                if ($there.Contains([IO.Path]::GetRelativePath($root, $f.FullName).Replace('\', '/'))) { Remove-Item -LiteralPath $f.FullName } else { $script:missing++ }
            }
            if ($missing) {
                $null = Invoke-Az storage, container, create, '-n', 'adefhelpdesk-files'
                $null = Invoke-Az storage, blob, 'upload-batch', '-s', $root, '-d', 'adefhelpdesk-files'
            }
            Write-Output "$missing attachments were missing in Azure Storage and are back"
        }
    }

    $script:connection = ''; $script:left = -1; $script:now = @{}
    Use-SqlFirewall $sub $m.backupGroup $server {
        $sql = @{ Server = $server; Database = $database }
        $diff = @(Compare-Counts $counts (Get-RowCounts $sql))
        if ($diff) { throw "The database does not match the manifest: $($diff -join '; ')" }
        if ($clone) {
            $p = @{ mailbox = $OwnerMailbox; domain = $OwnerDomain; storage = $ownStorage; siteUrl = "https://$SiteName.azurewebsites.net" }
            $null = Invoke-Sql @sql -Query (Get-Content "$PSScriptRoot/Protect-Clone.sql" -Raw) -Parameters $p
            $other = "NULLIF(LTRIM(RTRIM({0})), '') IS NOT NULL AND NOT (LEFT({0}, LEN(@mailbox) + 1) = @mailbox + '+' AND RIGHT({0}, LEN(@domain) + 1) = '@' + @domain)"
            $check = foreach ($c in 'ADefHelpDesk_Users.Email', 'AspNetUsers.Email', 'ADefHelpDesk_Tasks.RequesterEmail') {
                $t, $f = $c -split '\.'
                "(SELECT COUNT(*) FROM $t WHERE $($other -f $f))"
            }
            $check = @($check) + "(SELECT COUNT(*) FROM ADefHelpDesk_Settings WHERE SettingName = 'SMTPFromEmail' AND $($other -f 'SettingValue'))"
            $script:left = (Invoke-Sql @sql -Query "SELECT $($check -join ' + ') AS N" -Parameters $p).N
            foreach ($r in (Invoke-Sql @sql -Query "SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings WHERE SettingName IN ('AzureStorageConnection', 'LogStorageConnection', 'SMTPServer')")) { $script:now[$r.SettingName] = [string]$r.SettingValue }
        }
        $script:connection = New-DatabaseUser $server $database
    }

    # The live connection string never reaches the clone: it is replaced inside the package
    $zip = [IO.Compression.ZipFile]::Open("$temp/b/wwwroot.zip", 'Update')
    $liveName = ''
    try {
        foreach ($entry in @($zip.Entries | Where-Object { $_.FullName -match '^appsettings(\.[^/]+)?\.json$' })) {
            $name = $entry.FullName
            $r = [IO.StreamReader]::new($entry.Open()); $text = $r.ReadToEnd(); $r.Dispose()
            $json = $text | ConvertFrom-Json -AsHashtable
            if ($name -eq 'appsettings.json' -and $json['ConnectionStrings'] -and $json['ConnectionStrings']['DefaultConnection']) { $liveName = Get-DatabaseName $json['ConnectionStrings']['DefaultConnection'] }
            if ($clone) { $text = Protect-AppSettings $text $connection $ownStorage }
            elseif ($name -eq 'appsettings.json') {
                if (-not $json['ConnectionStrings']) { $json['ConnectionStrings'] = @{} }
                $json['ConnectionStrings']['DefaultConnection'] = $connection
                $text = $json | ConvertTo-Json -Depth 20
            }
            else { continue }
            $entry.Delete(); $w = [IO.StreamWriter]::new($zip.CreateEntry($name).Open()); $w.Write($text); $w.Dispose()
        }
    }
    finally { $zip.Dispose() }

    # Going back: uploads that are newer than the backup are kept
    $uploads = @($m.PSObject.Properties['uploadFolders']?.Value | Where-Object { $_ })
    if (-not $m.PSObject.Properties['uploadFolders']) {
        # A manifest from before upload folders were listed
        $f = Resolve-UploadFolder $m.fileUploadPath
        if ($f.Kind -ne 'unsupported') { $uploads = @([pscustomobject]@{ folder = $f.Folder; file = '' }) }
    }
    $since = ConvertTo-Utc ($m.PSObject.Properties['filesUtc']?.Value ?? $m.PSObject.Properties['stoppedUtc']?.Value ?? $m.takenUtc)
    $late = @()
    if (-not $clone) {
        foreach ($folder in @($uploads | ForEach-Object { $_.folder })) {
            foreach ($f in @(Invoke-Kudu $SiteName "vfs/$(ConvertTo-KuduPath $folder)/" -AllowMissing)) {
                if ($f -and $f.mime -ne 'inode/directory' -and (ConvertTo-Utc $f.mtime) -gt $since) {
                    $file = "$temp/late-$($late.Count)"
                    Invoke-Kudu $SiteName "vfs/$(ConvertTo-KuduPath "$folder/$($f.name)")" -OutFile $file; $late += @{ Path = "$folder/$($f.name)"; File = $file }
                    Use-Storage $storage { $null = Invoke-Az storage, blob, upload, '-c', $m.container, '-n', "$($m.folder)/late-uploads/$folder/$($f.name)", '-f', $file, '--overwrite' }
                }
            }
        }
    }

    # Settings. The connection string is always that of the new database
    $default = @{ value = $connection; type = 'SQLAzure' }
    $wanted = [ordered]@{ netFrameworkVersion = $m.runtime }
    foreach ($n in 'use32BitWorkerProcess', 'managedPipelineMode', 'webSocketsEnabled', 'virtualApplications', 'defaultDocuments', 'http20Enabled', 'websiteTimeZone') { if ($null -ne $saved.web[$n]) { $wanted[$n] = $saved.web[$n] } }
    if ($clone) {
        # Only settings that are known to be harmless. Everything else could name a live service
        $harmless = '^(LogTablePrefix|WEBSITE_TIME_ZONE|WEBSITE_LOAD_USER_PROFILE|WEBSITE_NODE_DEFAULT_VERSION|SCM_COMMAND_IDLE_TIMEOUT|(ExternalApi|Logging)(__|:).+)$'
        $keep = @{}; foreach ($n in $saved.appSettings.Keys) { if ($n -match $harmless) { $keep[$n] = $saved.appSettings[$n] } }
        $gone = @(@($saved.appSettings.Keys | Where-Object { $_ -notmatch $harmless }) + @($saved.connectionStrings.Keys | Where-Object { $_ -notin 'DefaultConnection', 'LogTables' }) | Sort-Object)
        if ($gone) { Write-Warning "Not copied to the clone, set your own values if a test needs them: $($gone -join ', ')" }
        # -Replace: a setting that a test left on the clone, such as an AI key, must go too
        Set-SiteSettings $path appsettings $keep -Replace
        Set-SiteSettings $path connectionstrings @{ DefaultConnection = $default; LogTables = @{ value = $ownStorage; type = 'Custom' } } -Replace
    }
    else {
        foreach ($n in 'alwaysOn', 'autoHealEnabled', 'autoHealRules', 'healthCheckPath') { if ($null -ne $saved.web[$n]) { $wanted[$n] = $saved.web[$n] } }
        Set-SiteSettings $path appsettings $saved.appSettings -Replace
        $all = $saved.connectionStrings; $all['DefaultConnection'] = $default
        Set-SiteSettings $path connectionstrings $all -Replace
        # Security settings are not loosened or tightened here: the owner decides
        $before = Get-Content "$temp/before.json" -Raw | ConvertFrom-Json -AsHashtable
        $differ = @(foreach ($n in 'minTlsVersion', 'ftpsState', 'ipSecurityRestrictions', 'ipSecurityRestrictionsDefaultAction', 'scmIpSecurityRestrictions', 'scmIpSecurityRestrictionsUseMain') {
                if ((ConvertTo-Json $before.web[$n] -Depth 10 -Compress) -ne (ConvertTo-Json $saved.web[$n] -Depth 10 -Compress)) { $n }
            }) + @(if ($before.httpsOnly -ne $saved.httpsOnly) { 'httpsOnly' })
        if ($differ) { Write-Warning "Security settings that changed since the backup were left as they are now: $($differ -join ', ')" }
    }
    $null = Invoke-Arm "$path/config/web" -Method PATCH -Body @{ properties = $wanted }
    $null = Invoke-Az webapp, deploy, '--subscription', $sub, '-g', $ResourceGroup, '-n', $SiteName, '--type', 'zip', '--clean', 'true', '--restart', 'false', '--src-path', "$temp/b/wwwroot.zip"
    foreach ($u in $uploads) { if ($u.file) { $null = Invoke-Kudu $SiteName "zip/$(ConvertTo-KuduPath $u.folder)/" -Method PUT -InFile "$temp/b/$($u.file)" } }
    foreach ($f in $late) { $null = Invoke-Kudu $SiteName "vfs/$(ConvertTo-KuduPath $f.Path)" -Method PUT -InFile $f.File }

    if ($clone) {
        # Clone gate: read back from the site what it would really use
        $bad = @()
        $wantedName = Get-DatabaseName $connection
        if ((Get-DatabaseName (Get-FileConnection $SiteName)) -ne $wantedName) { $bad += 'appsettings.json names another database' }
        if ((Get-DatabaseName (Get-SiteConnection $path)) -ne $wantedName) { $bad += 'App Service names another database' }
        if ($liveName -and $liveName -eq $wantedName) { $bad += 'the clone uses the live database' }
        if ($left -ne 0) { $bad += "$left addresses were not replaced" }
        foreach ($n in 'AzureStorageConnection', 'LogStorageConnection') { if ($now.ContainsKey($n) -and $now[$n] -ne $ownStorage) { $bad += "$n in the database is not the storage of the clone" } }
        if ($now['SMTPServer']) { $bad += 'the mail server of the live site is still set' }
        $strings = Get-SiteSettings $path connectionstrings; $values = Get-SiteSettings $path appsettings
        if ($strings['LogTables']?.value -ne $ownStorage) { $bad += 'the log storage in App Service is not that of the clone' }
        if (@($values.Keys | Where-Object { Test-ConnectionName $_ '.+' })) { $bad += 'an app setting replaces a connection string' }
        if (@($values.Keys | Where-Object { $_ -match '^Ai(__|:)ApiKey$' })) { $bad += 'an AI key is set in App Service' }
        $variables = @((Get-WebConfigVariables (Get-SiteFile $SiteName 'web.config')).Keys | Where-Object { $_ -and $_ -notin 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT' })
        if ($variables) { $bad += "web.config sets $($variables -join ', ')" }
        $foreign = @(Get-AccountNames (@($values.Values) + @($strings.Values | ForEach-Object { $_.value }) + @(& $readPackage)) | Where-Object { $_ -ne $ownName })
        if ($foreign) { $bad += "the settings name other storage accounts: $($foreign -join ', ')" }
        $web = (Invoke-Arm "$path/config/web").properties
        if ($web.ipSecurityRestrictionsDefaultAction -ne 'Deny' -or -not $web.scmIpSecurityRestrictionsUseMain) { $bad += 'the access restriction is not active' }
        if ($bad) { Stop-WithCode 3 "Clone gate: $($bad -join '; '). The site stays stopped" }
    }
    $null = Invoke-Arm "$path/start" -Method POST
    $expected = if ([string]$m.databaseVersion -lt '06') { 'version 5' } else { 'version 6, ready' }
    $p = Wait-SiteProbe $SiteName $expected
    Write-Output "Restored to the new database $database. $($late.Count) late uploads kept. Counts equal the manifest. The site answers: $($p.State)"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
finally { if ($temp -and (Test-Path $temp)) { Remove-Item $temp -Recurse -Force } }
