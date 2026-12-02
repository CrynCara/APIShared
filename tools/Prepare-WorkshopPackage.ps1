[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory, [Parameter(Mandatory)][string]$PackageId, [Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$MinimumAPISharedVersion,
    [string]$MinimumScriptExtenderVersion = '2.14.0', [string]$BootstrapMap = '', [string]$BootstrapGuid = '', [string]$BootstrapVersion = '', [string]$BootstrapFolder = '', [object[]]$Dependencies = @(), [object[]]$LegacyReleases = @(), [object[]]$NestedRootMigrations = @())
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'WorkshopPackage.ps1')
if ($PackageId -notmatch '^[A-Za-z0-9_-]+$' -or -not [Version]::TryParse($Version,[ref]([Version]$null))) { throw 'Invalid package identity/version.' }
if ($NestedRootMigrations.Count -and [version]$MinimumAPISharedVersion -lt [version]'0.84.0') { throw 'Nested root migrations require APIShared 0.84.0 or later.' }
$Directory = [IO.Path]::GetFullPath($Directory).TrimEnd('\','/')
$packagePayload = Join-Path $Directory 'Payload'
Assert-ApiWorkshopUnlinkedTree $packagePayload
$plugins = Join-Path $packagePayload 'BepInEx/plugins'
Expand-ApiWorkshopOptInLayout $plugins $MinimumAPISharedVersion {
    $roots = @(Get-ChildItem -LiteralPath $plugins -Force -Directory | ForEach-Object { 'BepInEx/plugins/'+$_.Name } | Sort-Object)
    if (-not $roots.Count -or $roots -match '^BepInEx/plugins/(APIShared_Serp|000shcdese)$') { throw 'Invalid roots.' }
    $files = @(Get-ChildItem -LiteralPath $packagePayload -Force -File -Recurse | ForEach-Object {
        $relative=$_.FullName.Substring($packagePayload.Length+1).Replace('\','/')
        if ($relative -notmatch '^BepInEx/plugins/[^/]+/.+' -or $relative -match '/(config|LobbyModSettings)(/|$)') { throw "Invalid payload target: $relative" }
        [ordered]@{Path=$relative;Size=$_.Length;Sha256=Get-WorkshopFileHash $_.FullName}
    } | Sort-Object { $_.Path })
    foreach ($root in $roots) { if (-not (Test-Path -LiteralPath (Join-Path $packagePayload ($root+'/info.json')))) { throw 'Root lacks info.json.' } }
    $manifest = [ordered]@{SchemaVersion=1;PackageId=$PackageId;Version=$Version;MinimumAPISharedVersion=$MinimumAPISharedVersion;MinimumScriptExtenderVersion=$MinimumScriptExtenderVersion;MaximumScriptExtenderVersion='';Roots=$roots;Files=$files;Dependencies=@($Dependencies);LegacyReleases=@($LegacyReleases)}
    if ($NestedRootMigrations.Count) { $manifest.NestedRootMigrations = @($NestedRootMigrations) }
    if ($BootstrapMap) {
        if ([IO.Path]::GetFileName($BootstrapMap) -cne $BootstrapMap -or -not $BootstrapMap.EndsWith('.map') -or -not $BootstrapGuid -or -not $BootstrapVersion -or $BootstrapFolder -notmatch '^BepInEx/plugins/[^/]+$' -or $roots -contains $BootstrapFolder) { throw 'Invalid bootstrap.' }
        $manifest.Bootstrap=[ordered]@{MapFile=$BootstrapMap;Guid=$BootstrapGuid;Version=$BootstrapVersion;PluginFolder=$BootstrapFolder}
    }
    $text=($manifest | ConvertTo-Json -Depth 20).Replace("`r`n","`n").Replace("`n","`r`n")+"`r`n"
    $path = Join-Path $Directory 'apishared-workshop.json'
    Assert-ApiWorkshopUnlinkedPath $path
    $temporary = $path + '.' + [Guid]::NewGuid().ToString('N')
    try {
        [IO.File]::WriteAllText($temporary, $text, [Text.UTF8Encoding]::new($false))
        if ([IO.File]::ReadAllText($temporary, [Text.Encoding]::UTF8) -cne $text) { throw 'Manifest write mismatch.' }
        if ([IO.File]::Exists($path)) { [IO.File]::Replace($temporary, $path, [NullString]::Value) }
        else { [IO.File]::Move($temporary, $path) }
    } finally {
        [IO.File]::Delete($temporary)
    }
    return $manifest
}
