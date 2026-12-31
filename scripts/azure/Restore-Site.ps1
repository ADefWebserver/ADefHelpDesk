#Requires -Version 7
<#
.SYNOPSIS
Restores a backup: as a harmless clone on a test site (-CloneDatabase), or on the site it was taken from (going back).
.DESCRIPTION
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
    [switch]$AllowLive
)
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
        if ($CloneDatabase -eq $m.databaseCopy) { Stop-WithCode 3 'Refused: the clone needs a database of its own' }
    }
    else {
        if (-not $same) { Stop-WithCode 3 'Refused: the manifest is of another site. Use -CloneDatabase for a clone' }
        if (-not $AllowLive) { Stop-WithCode 3 'Refused: going back needs -AllowLive' }
    }
    if (-not $PSCmdlet.ShouldProcess($SiteName, $(if ($clone) { 'Restore as a clone' } else { 'Go back to the backup' }))) { exit 0 }

    $temp = Join-Path ([IO.Path]::GetTempPath()) "adhd-$(New-Guid)"; $null = New-Item -ItemType Directory $temp
    $storage = Get-StorageConnection "/subscriptions/$sub/resourceGroups/$($m.backupGroup)/providers/Microsoft.Storage/storageAccounts/$($m.storageAccount)"
    Get-BackupFiles $m "$temp/b" $storage
    $counts = [ordered]@{}; $m.counts.PSObject.Properties | ForEach-Object { $counts[$_.Name] = $_.Value }

    $changed = $true
    $null = Invoke-Arm "$path/stop" -Method POST
    $server = $m.databaseServer
    $database = if ($clone) { $CloneDatabase } else { $m.databaseCopy }
    if ($clone) { $null = Invoke-Az sql, db, copy, '--subscription', $sub, '-g', $m.backupGroup, '-s', $server, '-n', $m.databaseCopy, '--dest-name', $CloneDatabase }

    $ownStorage = ''
    if ($clone -and $m.storageFileType -eq 'AzureStorage') {
        $account = @((Invoke-Arm "/subscriptions/$sub/resourceGroups/$ResourceGroup/providers/Microsoft.Storage/storageAccounts" -ApiVersion '2023-01-01').value)[0]
        $ownStorage = Get-StorageConnection $account.id
        Use-Storage $ownStorage {
            $null = Invoke-Az storage, container, create, '-n', 'adefhelpdesk-files'
            if (Test-Path "$temp/b/attachments.zip") {
                Expand-Archive "$temp/b/attachments.zip" "$temp/attachments"
                $null = Invoke-Az storage, blob, 'upload-batch', '-s', "$temp/attachments", '-d', 'adefhelpdesk-files', '--overwrite'
            }
        }
    }

    $script:connection = ''; $script:left = -1
    Use-SqlFirewall $sub $m.backupGroup $server {
        $sql = @{ Server = $server; Database = $database }
        $diff = @(Compare-Counts $counts (Get-RowCounts $sql))
        if ($diff) { throw "The database does not match the manifest: $($diff -join '; ')" }
        if ($clone) {
            $p = @{ mailbox = $OwnerMailbox; domain = $OwnerDomain; storage = $ownStorage; siteUrl = "https://$SiteName.azurewebsites.net" }
            $null = Invoke-Sql @sql -Query (Get-Content "$PSScriptRoot/Protect-Clone.sql" -Raw) -Parameters $p
            $check = foreach ($c in 'ADefHelpDesk_Users.Email', 'AspNetUsers.Email', 'ADefHelpDesk_Tasks.RequesterEmail') {
                $t, $f = $c -split '\.'
                "(SELECT COUNT(*) FROM $t WHERE NULLIF(LTRIM(RTRIM($f)), '') IS NOT NULL AND NOT (LEFT($f, LEN(@mailbox) + 1) = @mailbox + '+' AND RIGHT($f, LEN(@domain) + 1) = '@' + @domain))"
            }
            $script:left = (Invoke-Sql @sql -Query "SELECT $($check -join ' + ') AS N" -Parameters $p).N
            $script:storageNow = [string](Invoke-Sql @sql -Query "SELECT SettingValue AS V FROM ADefHelpDesk_Settings WHERE SettingName = 'AzureStorageConnection'").V
        }
        $script:connection = New-DatabaseUser $server $database
    }

    # The live connection string never reaches the clone: it is replaced inside the package
    $zip = [IO.Compression.ZipFile]::Open("$temp/b/wwwroot.zip", 'Update')
    $liveName = ''
    try {
        $entry = $zip.GetEntry('appsettings.json')
        if ($entry) {
            $r = [IO.StreamReader]::new($entry.Open()); $json = $r.ReadToEnd() | ConvertFrom-Json -AsHashtable; $r.Dispose()
            if ($json['ConnectionStrings'] -and $json['ConnectionStrings']['DefaultConnection']) { $liveName = Get-DatabaseName $json['ConnectionStrings']['DefaultConnection'] }
            if (-not $json['ConnectionStrings']) { $json['ConnectionStrings'] = @{} }
            $json['ConnectionStrings']['DefaultConnection'] = $connection
            $entry.Delete(); $w = [IO.StreamWriter]::new($zip.CreateEntry('appsettings.json').Open()); $w.Write(($json | ConvertTo-Json -Depth 20)); $w.Dispose()
        }
    }
    finally { $zip.Dispose() }

    # Going back: uploads that are newer than the backup are kept
    $late = @()
    if (-not $clone -and $m.storageFileType -ne 'AzureStorage' -and $m.fileUploadPath -like 'C:\home\*') {
        $folder = ($m.fileUploadPath.Substring(8) -replace '\\', '/').Trim('/')
        foreach ($f in @(Invoke-Kudu $SiteName "vfs/$folder/" -AllowMissing)) {
            if ($f -and $f.mime -ne 'inode/directory' -and ([DateTime]$f.mtime).ToUniversalTime() -gt ([DateTime]$m.takenUtc).ToUniversalTime()) {
                Invoke-Kudu $SiteName "vfs/$folder/$([Uri]::EscapeDataString($f.name))" -OutFile "$temp/$($f.name)"; $late += @{ Path = "$folder/$($f.name)"; File = "$temp/$($f.name)" }
                Use-Storage $storage { $null = Invoke-Az storage, blob, upload, '-c', $m.container, '-n', "$($m.folder)/late-uploads/$($f.name)", '-f', "$temp/$($f.name)", '--overwrite' }
            }
        }
    }

    Set-SiteSettings $path connectionstrings @{ DefaultConnection = @{ value = $connection; type = 'SQLAzure' } }
    $null = Invoke-Arm "$path/config/web" -Method PATCH -Body @{ properties = @{ netFrameworkVersion = $m.runtime } }
    $null = Invoke-Az webapp, deploy, '--subscription', $sub, '-g', $ResourceGroup, '-n', $SiteName, '--type', 'zip', '--clean', 'true', '--restart', 'false', '--src-path', "$temp/b/wwwroot.zip"
    foreach ($f in $late) { $null = Invoke-Kudu $SiteName "vfs/$($f.Path)" -Method PUT -Body ([IO.File]::ReadAllBytes($f.File)) }

    if ($clone) {
        # Clone gate: read back from the site what it would really use
        $bad = @()
        $wanted = Get-DatabaseName $connection
        if ((Get-DatabaseName (Get-FileConnection $SiteName)) -ne $wanted) { $bad += 'appsettings.json names another database' }
        if ((Get-DatabaseName (Get-SiteConnection $path)) -ne $wanted) { $bad += 'App Service names another database' }
        if ($liveName -and $liveName -eq $wanted) { $bad += 'the clone uses the live database' }
        if ($left -ne 0) { $bad += "$left addresses were not replaced" }
        if ($storageNow -ne $ownStorage) { $bad += 'the attachment storage is not that of the clone' }
        $web = (Invoke-Arm "$path/config/web").properties
        if ($web.ipSecurityRestrictionsDefaultAction -ne 'Deny' -or -not $web.scmIpSecurityRestrictionsUseMain) { $bad += 'the access restriction is not active' }
        if ($bad) { Stop-WithCode 3 "Clone gate: $($bad -join '; '). The site stays stopped" }
    }
    $null = Invoke-Arm "$path/start" -Method POST
    $expected = if ([string]$m.databaseVersion -lt '06') { 'version 5' } else { 'version 6, ready' }
    $p = Wait-SiteProbe $SiteName $expected
    Write-Output "Restored. $($late.Count) late uploads kept. Counts equal the manifest. The site answers: $($p.State)"
}
catch { Stop-WithCode $(if ($changed) { 2 } else { 1 }) "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
finally { if ($temp -and (Test-Path $temp)) { Remove-Item $temp -Recurse -Force } }
