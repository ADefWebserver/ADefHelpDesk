# Shared by the scripts in this folder. Nothing here writes a secret to the screen or to a log.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$script:Token = @{}
$script:WebApi = '2022-03-01'
$script:SqlApi = '2021-11-01'

function Invoke-Az {
    # Runs az and returns its output as an object. Do not pass secrets: they would be in the process list
    param([Parameter(Mandatory)][string[]]$Arguments)
    $out = & az @Arguments --only-show-errors --output json 2>&1
    $text = ($out | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "az $($Arguments[0..2] -join ' ') failed: $(($out | Out-String).Trim())" }
    if ($text.Trim()) { $text | ConvertFrom-Json }
}

function Get-Token {
    param([string]$Resource = 'https://management.azure.com/')
    if (-not $script:Token[$Resource] -or $script:Token[$Resource].Until -lt (Get-Date)) {
        $t = Invoke-Az account, get-access-token, '--resource', $Resource
        # az may return a token from its cache that is about to end: with less than 5 minutes left it gets a new one
        $script:Token[$Resource] = @{ Value = $t.accessToken; Until = [DateTimeOffset]::FromUnixTimeSeconds($t.expires_on).LocalDateTime.AddMinutes(-3) }
    }
    $script:Token[$Resource].Value
}

function Invoke-Arm {
    param([Parameter(Mandatory)][string]$Path, [string]$Method = 'GET', $Body, [string]$ApiVersion = $script:WebApi, [switch]$AllowMissing)
    $a = @{ Uri = "https://management.azure.com$Path`?api-version=$ApiVersion"; Method = $Method; Headers = @{ Authorization = "Bearer $(Get-Token)" }; StatusCodeVariable = 'status'; SkipHttpErrorCheck = $true; ResponseHeadersVariable = 'headers' }
    if ($null -ne $Body) { $a.Body = ($Body | ConvertTo-Json -Depth 20); $a.ContentType = 'application/json' }
    $r = Invoke-RestMethod @a
    if ($AllowMissing -and $status -eq 404) { return $null }
    if ($status -ge 400) { throw "$Method $($Path -replace '^/subscriptions/[^/]+','') answered $status`: $($r.error.message)" }
    if ($status -in 201, 202 -and $headers['Azure-AsyncOperation']) {
        do {
            Start-Sleep 4
            $op = Invoke-RestMethod -Uri $headers['Azure-AsyncOperation'][0] -Headers @{ Authorization = "Bearer $(Get-Token)" }
        } while ($op.status -notin 'Succeeded', 'Failed', 'Canceled')
        if ($op.status -ne 'Succeeded') { throw "$Method $($Path -replace '^/subscriptions/[^/]+','') ended as $($op.status): $($op.PSObject.Properties['error']?.Value.message)" }
    }
    $r
}

function Get-SitePath { param($Subscription, $ResourceGroup, $SiteName) "/subscriptions/$Subscription/resourceGroups/$ResourceGroup/providers/Microsoft.Web/sites/$SiteName" }

function Resolve-Subscription { param([string]$Subscription) (Invoke-Az account, show, '--subscription', $Subscription).id }

function Test-TestSite {
    # True when the site is marked as a test site
    param([string]$SitePath)
    $site = Invoke-Arm $SitePath
    [bool]($site.PSObject.Properties['tags']?.Value.PSObject.Properties['purpose']?.Value -eq 'test')
}

function Get-SiteSettings {
    # Names and values of 'appsettings' or 'connectionstrings', as a hashtable. Holds secrets
    param([string]$SitePath, [ValidateSet('appsettings', 'connectionstrings')][string]$Kind)
    $h = @{}
    foreach ($p in (Invoke-Arm "$SitePath/config/$Kind/list" -Method POST).properties.PSObject.Properties) { $h[$p.Name] = $p.Value }
    $h
}

function Set-SiteSettings {
    # Adds or replaces values and keeps the others. -Replace removes the others
    param([string]$SitePath, [ValidateSet('appsettings', 'connectionstrings')][string]$Kind, [System.Collections.IDictionary]$Values, [switch]$Replace)
    $all = if ($Replace) { @{} } else { Get-SiteSettings $SitePath $Kind }
    foreach ($k in $Values.Keys) { $all[$k] = $Values[$k] }
    $null = Invoke-Arm "$SitePath/config/$Kind" -Method PUT -Body @{ properties = $all }
}

function Invoke-Kudu {
    param([string]$SiteName, [string]$Path, [string]$Method = 'GET', [string]$OutFile, [string]$InFile, $Body, [switch]$AllowMissing)
    $a = @{ Uri = "https://$SiteName.scm.azurewebsites.net/api/$Path"; Method = $Method; Headers = @{ Authorization = "Bearer $(Get-Token)" }; SkipHttpErrorCheck = $true; StatusCodeVariable = 'status' }
    if ($OutFile) { $a.Remove('SkipHttpErrorCheck'); $a.OutFile = $OutFile }
    if ($null -ne $Body) { $a.Body = $Body; $a.Headers['If-Match'] = '*' }
    if ($InFile) { $a.InFile = $InFile; $a.Headers['If-Match'] = '*' }
    $r = Invoke-RestMethod @a
    if ($OutFile) { return }
    if ($AllowMissing -and $status -eq 404) { return $null }
    if ($status -ge 400) { throw "Kudu $Method $Path answered $status" }
    $r
}

function ConvertTo-KuduPath { param([string]$Folder) (($Folder -split '/') | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/' }

function Test-SiteFolder {
    # Whether a folder below C:\home exists on the site
    param([string]$SiteName, [string]$Folder)
    $r = Invoke-WebRequest -Uri "https://$SiteName.scm.azurewebsites.net/api/vfs/$(ConvertTo-KuduPath $Folder)/" -Headers @{ Authorization = "Bearer $(Get-Token)" } -SkipHttpErrorCheck
    if ($r.StatusCode -eq 404) { return $false }
    if ($r.StatusCode -ge 400) { throw "Reading the folder $Folder answered $($r.StatusCode)" }
    $true
}

function Resolve-UploadFolder {
    # Where an upload path of the app is: Kind 'wwwroot' (part of wwwroot.zip), 'home' (a folder of its own) or 'unsupported'.
    # Folder is the path below C:\home, with / between the parts. Only C:\home (or D:\home) can be read, and only it is kept by App Service
    param([string]$Path)
    $p = ("$Path".Trim() -replace '/', '\') -replace '\\{2,}', '\'
    $kind = 'unsupported'; $folder = ''
    if ($p -match '^[CD]:\\home\\(.+?)\\?$' -and $p -notmatch '(^|\\)\.{1,2}(\\|$)') {
        $folder = $Matches[1] -replace '\\', '/'
        # 'site' holds wwwroot: putting it back would undo the deployment
        $kind = if ($folder -match '^site/wwwroot(/|$)') { 'wwwroot' } elseif ($folder -eq 'site') { 'unsupported' } else { 'home' }
    }
    [pscustomobject]@{ Path = $Path; Kind = $kind; Folder = $folder }
}

function Get-SiteFile {
    # A text file of the site, as a string. $null when it does not exist
    param([string]$SiteName, [string]$RelativePath)
    $r = Invoke-WebRequest -Uri "https://$SiteName.scm.azurewebsites.net/api/vfs/site/wwwroot/$RelativePath" -Headers @{ Authorization = "Bearer $(Get-Token)" } -SkipHttpErrorCheck
    if ($r.StatusCode -eq 404) { return $null }
    if ($r.StatusCode -ge 400) { throw "Reading $RelativePath answered $($r.StatusCode)" }
    [Text.Encoding]::UTF8.GetString($r.RawContentStream.ToArray()).TrimStart([char]0xFEFF)
}

function Get-FileConnection {
    param([string]$SiteName)
    $json = Get-SiteFile $SiteName 'appsettings.json'
    if (-not $json) { return '' }
    $c = ($json | ConvertFrom-Json -AsHashtable)['ConnectionStrings']
    if ($c -and $c['DefaultConnection']) { $c['DefaultConnection'] } else { '' }
}

function Get-WebConfigVariables {
    # Names and values of the environment variables in a web.config. The app gets them, and they win over App Service
    param([string]$Xml)
    $h = [ordered]@{}
    if ($Xml) { foreach ($v in ([xml]$Xml.TrimStart([char]0xFEFF)).SelectNodes("//*[local-name()='aspNetCore']//*[local-name()='environmentVariable']")) { $h[$v.GetAttribute('name')] = $v.GetAttribute('value') } }
    $h
}

function Test-ConnectionName {
    # Whether an environment variable sets a connection string of the app. -Name '.+' means any
    param([string]$Variable, [string]$Name = 'DefaultConnection')
    $Variable -match "^((SQLAZURE|SQL|MYSQL|POSTGRESQL|CUSTOM)CONNSTR_|ConnectionStrings(__|:))$Name$"
}

function Get-ConnectionOverride {
    # Where a DefaultConnection is set that would win over the one the scripts read and write, or nothing
    param([string]$SitePath)
    foreach ($n in (Get-SiteSettings $SitePath appsettings).Keys) { if (Test-ConnectionName $n) { "the app setting $n" } }
    foreach ($n in (Get-WebConfigVariables (Get-SiteFile ($SitePath -split '/')[-1] 'web.config')).Keys) { if (Test-ConnectionName $n) { "$n in web.config" } }
}

function Get-DeployProblem {
    # Why Azure would refuse a package, or nothing
    param([string]$SitePath, [System.Collections.IDictionary]$AppSettings)
    foreach ($n in $AppSettings.Keys) { if ($n -eq 'WEBSITE_RUN_FROM_PACKAGE' -and $AppSettings[$n] -and "$($AppSettings[$n])" -ne '0') { return 'WEBSITE_RUN_FROM_PACKAGE is set, so the site folder is read-only' } }
    $source = (Invoke-Arm "$SitePath/config/web").properties.scmType
    if ($source -and $source -notin 'None', 'OneDeploy', 'ZipDeploy') { "the site is linked to source control ($source). Use Sync in the Deployment Center, or disconnect it first" }
}

function Get-SiteConnection {
    # DefaultConnection of a site: App Service wins over the file, as in the app. Holds a password
    param([string]$SitePath)
    $other = @(Get-ConnectionOverride $SitePath)
    if ($other) { throw "DefaultConnection is set by $($other -join ' and '), so it is not certain which database the site uses. Move it to the connection strings of App Service, type SQLAzure, and remove it there" }
    $c = (Get-SiteSettings $SitePath connectionstrings)['DefaultConnection']
    if ($c) { return $c.value }
    Get-FileConnection ($SitePath -split '/')[-1]
}

function Get-DatabaseName { param([string]$Connection) ([System.Data.SqlClient.SqlConnectionStringBuilder]::new($Connection)) | ForEach-Object { "$($_.DataSource.ToLowerInvariant() -replace '^tcp:' -replace ',1433$')/$($_.InitialCatalog.ToLowerInvariant())" } }

function Invoke-Sql {
    # Runs one batch. -Server/-Database use the Azure sign-in of the caller, -Connection a connection string
    param([string]$Connection, [string]$Server, [string]$Database, [Parameter(Mandatory)][string]$Query, [hashtable]$Parameters = @{}, [int]$Timeout = 300)
    $cs = if ($Connection) { $Connection } else { "Server=tcp:$Server.database.windows.net,1433;Database=$Database;Encrypt=True;Connect Timeout=30" }
    $conn = [System.Data.SqlClient.SqlConnection]::new($cs)
    if (-not $Connection) { $conn.AccessToken = Get-Token 'https://database.windows.net/' }
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand(); $cmd.CommandText = $Query; $cmd.CommandTimeout = $Timeout
        foreach ($k in $Parameters.Keys) { $null = $cmd.Parameters.Add("@$k", [System.Data.SqlDbType]::NVarChar, -1); $cmd.Parameters["@$k"].Value = [string]$Parameters[$k] }
        $table = [System.Data.DataTable]::new()
        $table.Load($cmd.ExecuteReader())
        foreach ($row in $table.Rows) { $row }
    }
    finally { $conn.Dispose() }
}

function Get-RowCounts {
    param([hashtable]$Sql)
    $o = [ordered]@{}
    foreach ($r in (Invoke-Sql @Sql -Query (Get-Content "$PSScriptRoot/Row-Counts.sql" -Raw))) { $o[$r.Name] = [long]$r.Rows }
    $o
}

function Compare-Counts {
    param($Expected, $Actual)
    foreach ($k in $Expected.Keys) { if ([long]$Expected[$k] -ne [long]$Actual[$k]) { "$k`: expected $($Expected[$k]), found $($Actual[$k])" } }
}

function Get-SiteProbe {
    # Which version runs, without signing in
    param([string]$SiteName)
    $s = foreach ($p in '/js/screen-help-client.js', '/api/V1/GetCurrentVersion') {
        try { [int](Invoke-WebRequest "https://$SiteName.azurewebsites.net$p" -SkipHttpErrorCheck -TimeoutSec 60 -MaximumRedirection 0 -ErrorAction SilentlyContinue).StatusCode } catch { 0 }
    }
    $state = switch ("$($s[0]) $($s[1])") { '404 401' { 'version 5' } '200 503' { 'version 6, not finished' } '200 401' { 'version 6, ready' } default { 'unknown' } }
    [pscustomobject]@{ Client = $s[0]; Api = $s[1]; State = $state }
}

function Wait-SiteProbe {
    param([string]$SiteName, [string[]]$State, [int]$Seconds = 180)
    $end = (Get-Date).AddSeconds($Seconds)
    do { $p = Get-SiteProbe $SiteName; if ($p.State -in $State) { return $p }; Start-Sleep 5 } while ((Get-Date) -lt $end)
    throw "The probe answered $($p.Client) and $($p.Api) ($($p.State)), expected: $($State -join ' or ')"
}

function Use-SqlFirewall {
    # Opens an Azure SQL server for this computer while the block runs
    param([string]$Subscription, [string]$ResourceGroup, [string]$Server, [scriptblock]$Do)
    $ip = Get-MyIp
    $rule = "/subscriptions/$Subscription/resourceGroups/$ResourceGroup/providers/Microsoft.Sql/servers/$Server/firewallRules/script-$PID"
    $null = Invoke-Arm $rule -Method PUT -ApiVersion $script:SqlApi -Body @{ properties = @{ startIpAddress = $ip; endIpAddress = $ip } }
    try { & $Do } finally { $null = Invoke-Arm $rule -Method DELETE -ApiVersion $script:SqlApi }
}

function Get-MyIp { (Invoke-RestMethod 'https://api.ipify.org').Trim() }

function New-Secret { param([int]$Bytes = 24) 'Aa1-' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes($Bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_') }

function New-SqlServer {
    # An Azure SQL server whose administrator is the caller. The SQL administrator's password is random and not kept
    param([string]$Subscription, [string]$ResourceGroup, [string]$Name, [string]$Location)
    $path = "/subscriptions/$Subscription/resourceGroups/$ResourceGroup/providers/Microsoft.Sql/servers/$Name"
    if (Invoke-Arm $path -ApiVersion $script:SqlApi -AllowMissing) { return }
    $me = Invoke-Az ad, 'signed-in-user', show
    $null = Invoke-Arm $path -Method PUT -ApiVersion $script:SqlApi -Body @{ location = $Location; tags = @{ purpose = 'test' }; properties = @{
            administratorLogin = 'sqladmin' + (Get-Random -Maximum 99999); administratorLoginPassword = (New-Secret); minimalTlsVersion = '1.2'
            administrators = @{ administratorType = 'ActiveDirectory'; principalType = 'User'; login = $me.userPrincipalName; sid = $me.id; tenantId = (Invoke-Az account, show, '--subscription', $Subscription).tenantId; azureADOnlyAuthentication = $false } } }
    # App Service reaches the server through this rule
    $null = Invoke-Arm "$path/firewallRules/AllowAllMicrosoftAzureIps" -Method PUT -ApiVersion $script:SqlApi -Body @{ properties = @{ startIpAddress = '0.0.0.0'; endIpAddress = '0.0.0.0' } }
}

function New-DatabaseUser {
    # A user that exists only inside this database. Returns the connection string
    param([string]$Server, [string]$Database)
    $user = 'app' + (Get-Random -Maximum 999999); $password = New-Secret
    $null = Invoke-Sql -Server $Server -Database $Database -Query "CREATE USER [$user] WITH PASSWORD = '$password'; ALTER ROLE db_owner ADD MEMBER [$user];"
    "Server=tcp:$Server.database.windows.net,1433;Database=$Database;User ID=$user;Password=$password;Encrypt=True;TrustServerCertificate=False;Connection Timeout=30"
}

function Get-StorageConnection {
    param([string]$AccountId)
    $key = (Invoke-Arm "$AccountId/listKeys" -Method POST -ApiVersion '2023-01-01').keys[0].value
    "DefaultEndpointsProtocol=https;AccountName=$(($AccountId -split '/')[-1]);AccountKey=$key;EndpointSuffix=core.windows.net"
}

function Get-StorageProblem {
    # Why an existing storage account may not be used, or nothing. Turning public access off for the account also closes every container in it.
    # With -Site, the account must carry the tag site=<name>: then no other site uses it
    param([string]$AccountId, [string]$Site = '', [switch]$AllowMissing)
    $name = ($AccountId -split '/')[-1]
    $account = Invoke-Arm $AccountId -ApiVersion '2023-01-01' -AllowMissing
    if (-not $account) { if (-not $AllowMissing) { "storage account $name does not exist" }; return }
    if ($account.properties.PSObject.Properties['allowBlobPublicAccess']?.Value -ne $false) { return "storage account $name allows public access to blobs. Turn off 'Allow Blob anonymous access' in its configuration, or use another account" }
    if ($Site -and $account.PSObject.Properties['tags']?.Value.PSObject.Properties['site']?.Value -ne $Site) { return "storage account $name does not have the tag site=$Site, so it may belong to another site" }
}

function Get-AccountNames {
    # The storage accounts that are named in connection strings or addresses, in lower case
    param([string[]]$Text)
    @(foreach ($t in $Text) {
            foreach ($x in [regex]::Matches("$t", 'AccountName=([a-z0-9]+)|://([a-z0-9]+)(?:-secondary)?\.(?:blob|table|queue|file|dfs)\.', 'IgnoreCase')) { ($x.Groups[1].Value + $x.Groups[2].Value).ToLowerInvariant() }
        }) | Sort-Object -Unique
}

function New-PrivateStorage {
    param([string]$Subscription, [string]$ResourceGroup, [string]$Name, [string]$Location, [string]$Site = '')
    $id = "/subscriptions/$Subscription/resourceGroups/$ResourceGroup/providers/Microsoft.Storage/storageAccounts/$Name"
    $problem = Get-StorageProblem $id -Site $Site -AllowMissing
    if ($problem) { throw $problem }
    if (-not (Invoke-Arm $id -ApiVersion '2023-01-01' -AllowMissing)) {
        $tags = if ($Site) { '--tags', 'purpose=test', "site=$Site" } else { @() }
        $null = Invoke-Az (@('storage', 'account', 'create') + $tags + @( '--subscription', $Subscription, '-g', $ResourceGroup, '-n', $Name, '-l', $Location, '--sku', 'Standard_LRS', '--min-tls-version', 'TLS1_2', '--allow-blob-public-access', 'false', '--https-only', 'true'))
    }
    $id
}

function Use-Storage {
    # Runs az storage commands against an account without putting its key on the command line
    param([string]$Connection, [scriptblock]$Do)
    $old = $env:AZURE_STORAGE_CONNECTION_STRING
    $env:AZURE_STORAGE_CONNECTION_STRING = $Connection
    try { & $Do } finally { $env:AZURE_STORAGE_CONNECTION_STRING = $old }
}

function Get-BackupFiles {
    # Downloads the files of a manifest and checks their hashes
    param($Manifest, [string]$Folder, [string]$StorageConnection)
    $null = New-Item -ItemType Directory -Force $Folder
    Use-Storage $StorageConnection {
        foreach ($f in $Manifest.files) {
            $null = Invoke-Az storage, blob, download, '-c', $Manifest.container, '-n', "$($Manifest.folder)/$($f.name)", '-f', "$Folder/$($f.name)"
            if ((Get-FileHash "$Folder/$($f.name)" -Algorithm SHA256).Hash -ne $f.sha256) { throw "The hash of $($f.name) in the backup is wrong" }
        }
    }
}

function ConvertTo-ResponseLine {
    # One line of a sqlpackage response file: a secret there is not in the process list. Backslashes are literal, and there is no way to write a "
    param([string]$Name, [string]$Value)
    if ($Value -notmatch '[\s"#]') { return "/${Name}:$Value" }
    if ($Value -match '["\r\n]' -or $Value.EndsWith('\')) { throw 'sqlpackage cannot read this database password from a file: it has a double quote, or it has a space or # and ends with a backslash. Change the password first' }
    "`"/${Name}:$Value`""
}

function Invoke-SqlPackage {
    # Runs sqlpackage with one secret in a file that exists only meanwhile. Returns the exit code and the output
    param([string]$Program, [string[]]$Arguments, [string]$SecretName, [string]$Secret)
    $file = Join-Path ([IO.Path]::GetTempPath()) "adhd-$(New-Guid).rsp"
    try {
        Set-Content $file (ConvertTo-ResponseLine $SecretName $Secret)
        $log = & $Program @Arguments "@$file" 2>&1
        [pscustomobject]@{ Code = $LASTEXITCODE; Log = ($log | Out-String).Replace($Secret, '***').Trim() }
    }
    finally { if (Test-Path $file) { Remove-Item $file -Force } }
}

function ConvertTo-Utc {
    # Azure sends some times without a zone: they are UTC
    param($Value)
    $d = [DateTime]$Value
    if ($d.Kind -eq 'Unspecified') { [DateTime]::SpecifyKind($d, 'Utc') } else { $d.ToUniversalTime() }
}

function Get-SiteModified { param([string]$SitePath) ConvertTo-Utc (Invoke-Arm $SitePath).properties.lastModifiedTimeUtc }

function Get-RunSinceStop {
    # Why a site may have run since a backup, or nothing when it stayed stopped. The activity log shows a start after up to
    # 20 minutes. A start also changes the modification time of the site at once, so a fresh change means: wait
    param([string]$Subscription, [string]$SitePath, $StoppedUtc, $ModifiedUtc)
    $site = (Invoke-Arm $SitePath).properties
    if ($site.state -ne 'Stopped') { return 'the site is not stopped' }
    $from = ConvertTo-Utc $StoppedUtc; $now = [DateTime]::UtcNow
    $filter = "eventTimestamp ge '$($from.ToString('yyyy-MM-ddTHH:mm:ssZ'))' and eventTimestamp le '$($now.AddMinutes(5).ToString('yyyy-MM-ddTHH:mm:ssZ'))' and resourceUri eq '$SitePath'"
    $uri = "https://management.azure.com/subscriptions/$Subscription/providers/Microsoft.Insights/eventtypes/management/values?api-version=2015-04-01&`$filter=$([Uri]::EscapeDataString($filter))"
    while ($uri) {
        $page = Invoke-RestMethod -Uri $uri -Headers @{ Authorization = "Bearer $(Get-Token)" }
        foreach ($e in $page.value) {
            # The filter has no fractions of a second
            if ($e.operationName.value -match '/(start|restart|slotsswap)/action$|^(Start|Restart)WebSite$' -and $e.status.value -ne 'Failed' -and (ConvertTo-Utc $e.eventTimestamp) -ge $from.AddSeconds(-1)) {
                return "the site was started again at $((ConvertTo-Utc $e.eventTimestamp).ToString('HH:mm:ss')) UTC"
            }
        }
        $uri = $page.PSObject.Properties['nextLink']?.Value
    }
    $modified = ConvertTo-Utc $site.lastModifiedTimeUtc
    if ([Math]::Abs(($modified - (ConvertTo-Utc $ModifiedUtc)).TotalSeconds) -gt 1 -and ($now - $modified).TotalMinutes -lt 20) {
        "the site was changed at $($modified.ToString('HH:mm:ss')) UTC, and Azure may not show yet whether it was started. Try again after $($modified.AddMinutes(20).ToString('HH:mm')) UTC, or make a new backup"
    }
}

function Protect-AppSettings {
    # The text of an appsettings file for a clone: no connection string and no AI key of the live site
    param([string]$Json, [string]$Database, [string]$LogTables)
    $j = $Json | ConvertFrom-Json -AsHashtable
    # .NET ignores case in these names, and also reads 'A:B' as a single name
    foreach ($k in @($j.Keys)) {
        if ($k -match '^(ConnectionStrings(:.*)?|Ai:ApiKey)$') { $j.Remove($k) }
        elseif ($k -eq 'Ai' -and $j[$k] -is [System.Collections.IDictionary]) { foreach ($n in @($j[$k].Keys)) { if ($n -eq 'ApiKey') { $j[$k].Remove($n) } } }
    }
    $j['ConnectionStrings'] = [ordered]@{ DefaultConnection = $Database; LogTables = $LogTables }
    $j | ConvertTo-Json -Depth 20
}

function Protect-WebConfig {
    # The text of web.config for a clone: only environment variables that cannot name a live service
    param([string]$Xml)
    $x = [xml]::new(); $x.PreserveWhitespace = $true; $x.LoadXml($Xml.TrimStart([char]0xFEFF))
    foreach ($a in $x.SelectNodes("//*[local-name()='aspNetCore']")) {
        if ($a.GetAttribute('arguments') -match 'ConnectionStrings|ApiKey|AccountKey|Password') { throw 'The arguments in web.config hold a setting of the live site' }
        foreach ($v in @($a.SelectNodes(".//*[local-name()='environmentVariable']"))) { if ($v.GetAttribute('name') -notin 'ASPNETCORE_ENVIRONMENT', 'DOTNET_ENVIRONMENT') { $null = $v.ParentNode.RemoveChild($v) } }
    }
    $x.OuterXml
}

function Stop-WithCode {
    # 1 nothing changed, 2 failed after a change, 3 refused
    param([int]$Code, [string]$Message)
    [Console]::Error.WriteLine($Message)
    exit $Code
}


# Users that belong to a server login cannot be created on Azure SQL. Removes users, logins, role members and permissions
# from a .bacpac, and corrects the checksum of its model. The scripts create their own user afterwards
function Remove-BacpacLogins([string]$Path) {
    $read = { param($e) $r = [IO.StreamReader]::new($e.Open()); try { $x = [xml]::new(); $x.PreserveWhitespace = $true; $x.Load($r); $x } finally { $r.Dispose() } }
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Update')
    try {
        $model = & $read $zip.GetEntry('model.xml')
        $gone = @($model.SelectNodes("//*[local-name()='Element' and (@Type='SqlUser' or @Type='SqlLogin' or @Type='SqlRoleMembership' or @Type='SqlPermissionStatement')]"))
        $names = @($gone | Where-Object { $_.GetAttribute('Type') -eq 'SqlUser' } | ForEach-Object { $_.GetAttribute('Name') })
        foreach ($e in $gone) { $null = $e.ParentNode.RemoveChild($e) }
        foreach ($n in $names) {
            foreach ($r in @($model.SelectNodes("//*[local-name()='References']") | Where-Object { $_.GetAttribute('Name') -eq $n })) {
                if ($r.ParentNode.ParentNode.GetAttribute('Name') -ne 'Authorizer') { throw 'The database has an object that depends on a database user' }
                $r.SetAttribute('Name', '[dbo]'); $r.SetAttribute('ExternalSource', 'BuiltIns')
            }
        }
        $memory = [IO.MemoryStream]::new(); $model.Save($memory); $bytes = $memory.ToArray()
        $origin = & $read $zip.GetEntry('Origin.xml')
        $origin.SelectSingleNode("//*[local-name()='Checksum' and @Uri='/model.xml']").InnerText = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        $memory = [IO.MemoryStream]::new(); $origin.Save($memory); $originBytes = $memory.ToArray()
        foreach ($f in @{ n = 'model.xml'; b = $bytes }, @{ n = 'Origin.xml'; b = $originBytes }) {
            $zip.GetEntry($f.n).Delete(); $w = $zip.CreateEntry($f.n).Open(); $w.Write($f.b, 0, $f.b.Length); $w.Dispose()
        }
    }
    finally { $zip.Dispose() }
}

Export-ModuleMember -Function *
