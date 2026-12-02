function Assert-ApiWorkshopUnlinkedPath([string]$Path) {
    for ($part = [IO.Path]::GetFullPath($Path); $part; $part = [IO.Path]::GetDirectoryName($part)) {
        try {
            if ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) { throw "Linked packaging path: $part" }
        } catch [IO.FileNotFoundException] { }
        catch [IO.DirectoryNotFoundException] { }
    }
}

function Assert-ApiWorkshopUnlinkedTree([string]$Directory) {
    Assert-ApiWorkshopUnlinkedPath $Directory
    if (-not [IO.Directory]::Exists($Directory)) { throw "Missing packaging directory: $Directory" }
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Directory)) {
        $attributes = [IO.File]::GetAttributes($entry)
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked packaging entry: $entry" }
        if ($attributes -band [IO.FileAttributes]::Directory) { Assert-ApiWorkshopUnlinkedTree $entry }
    }
}

function Get-ApiWorkshopAssetRows([string]$Directory) {
    Assert-ApiWorkshopUnlinkedTree $Directory
    $rows = [Collections.Generic.List[string]]::new()
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Recurse -Force) {
        $relative = $file.FullName.Substring($Directory.Length + 1).Replace('\','/')
        $rows.Add($relative + ':' + (Get-WorkshopFileHash $file.FullName))
    }
    $rows.Sort([StringComparer]::Ordinal)
    return $rows.ToArray()
}

function Sync-ApiWorkshopAssets {
    param([Parameter(Mandatory)][string]$Root)
    $Root = [IO.Path]::GetFullPath($Root).TrimEnd('\','/')
    $source = [IO.Path]::GetFullPath((Join-Path $Root 'Workshop'))
    $package = [IO.Path]::GetFullPath((Join-Path $Root 'BepInEx/plugins/APIShared_Serp'))
    $destination = [IO.Path]::GetFullPath((Join-Path $package 'Workshop'))
    # Only generated assets below this project's package can be replaced. Check
    # both trees before deletion, including links nested inside the old output.
    if (-not $package.StartsWith($Root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetDirectoryName($destination) -cne $package -or [IO.Path]::GetFileName($destination) -cne 'Workshop') {
        throw 'Unsafe generated Workshop directory.'
    }
    $expected = @(Get-ApiWorkshopAssetRows $source)
    if ($expected.Count -eq 0) { throw 'Workshop source assets are empty.' }
    Assert-ApiWorkshopUnlinkedPath $destination
    if ([IO.File]::Exists($destination)) { throw 'Generated Workshop destination is a file.' }
    if ([IO.Directory]::Exists($destination)) {
        Assert-ApiWorkshopUnlinkedTree $destination
        Remove-Item -LiteralPath $destination -Recurse -Force
    }
    [void][IO.Directory]::CreateDirectory($package)
    Copy-Item -LiteralPath $source -Destination $package -Recurse -Force
    $actual = @(Get-ApiWorkshopAssetRows $destination)
    $currentSource = @(Get-ApiWorkshopAssetRows $source)
    if (($expected -join "`n") -cne ($actual -join "`n") -or ($expected -join "`n") -cne ($currentSource -join "`n")) {
        throw 'Workshop package paths/hashes differ from current sources.'
    }
}

function Copy-ApiModOptionsView {
    param([Parameter(Mandatory)][string]$Root)
    $relative = 'Override/APISharedUI/Settings.xaml'
    $source = Join-Path $Root $relative
    $target = Join-Path $Root ('BepInEx/plugins/APIShared_Serp/' + $relative)
    Assert-ApiWorkshopUnlinkedPath $source
    Assert-ApiWorkshopUnlinkedPath $target
    $expected = Get-WorkshopFileHash $source
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    [IO.File]::Copy($source, $target, $true)
    if ((Get-WorkshopFileHash $target) -cne $expected -or (Get-WorkshopFileHash $source) -cne $expected) {
        throw 'APIShared Mod Options view differs from source.'
    }
}

# Only this previously shipped immutable view is obsolete. Never remove an
# edited copy or other files from the installed template directory.
function Remove-ApiLegacyWorkshopView {
    [CmdletBinding()]
    param([string]$Directory)
    foreach ($relative in @('Workshop/Workshop.xaml','Override/Workshop/Workshop.xaml')) {
        $path = Join-Path $Directory $relative
        Assert-ApiWorkshopUnlinkedPath $path
        if (-not [IO.File]::Exists($path)) { continue }
        if ((Get-WorkshopFileHash $path) -ceq '19ad493dddf6831f5cfe06f788ed4b7fb2c30af020bd159c304fd8ca2315e877') {
            Remove-Item -LiteralPath $path -Force
        } else {
            Write-Verbose ("Preserved unrecognized legacy Workshop view: $path")
        }
    }
}

function Get-WorkshopFileHash([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Dispose(); $stream.Dispose() }
}

function Assert-ApiWorkshopPathPart([string]$Name) {
    if ([string]::IsNullOrWhiteSpace($Name) -or $Name -eq '.' -or $Name.Contains('..') -or
        $Name -match '[\x00-\x1f\x7f<>:"/\\|?*\[\]]|[. ]$|^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)') {
        throw "Invalid package path component: $Name"
    }
}

# Run on the author's disposable release staging tree, before the manifest hashes are written.
function Expand-ApiWorkshopOptInLayout([string]$Plugins, [string]$MinimumAPISharedVersion, [scriptblock]$Complete) {
    Assert-ApiWorkshopUnlinkedTree $Plugins
    $roots = @(Get-ChildItem -LiteralPath $Plugins -Force -Directory)
    $identities = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $targets = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $moves = [Collections.Generic.List[object]]::new()
    $controls = [Collections.Generic.List[object]]::new()
    $steam = [Collections.Generic.List[object]]::new()
    $archives = [Collections.Generic.List[object]]::new()
    foreach ($infoFile in Get-ChildItem -LiteralPath $Plugins -Force -File -Recurse -Filter info.json) {
        $info = [IO.File]::ReadAllText($infoFile.FullName, [Text.Encoding]::UTF8) | ConvertFrom-Json
        $guid = [string]$info.GUID
        Assert-ApiWorkshopPathPart $guid
        if ($guid -in @('APIShared_Serp', '000shcdese') -or -not $identities.Add($guid)) {
            throw "Reserved or duplicate mod GUID: $guid"
        }
    }
    foreach ($root in $roots) {
        $infoPath = Join-Path $root.FullName 'info.json'
        $json = [IO.File]::ReadAllText($infoPath, [Text.Encoding]::UTF8)
        $info = $json | ConvertFrom-Json
        $optIn = $info.PSObject.Properties['APISharedExtractMods']
        $steamApps = $info.PSObject.Properties['SteamAppDependencies']
        if ($optIn) {
            if ($optIn.Value -isnot [array]) { throw "APISharedExtractMods must be an array: $infoPath" }
            if ($optIn.Value.Count -and ($steamApps -or $info.PSObject.Properties['APISharedSteamAssets'])) {
                throw "A Steam asset wrapper cannot extract child mods: $infoPath"
            }
            $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($relative in $optIn.Value) {
                if ($relative -isnot [string]) { throw "APISharedExtractMods requires string paths: $infoPath" }
                foreach ($part in $relative.Split('/')) { Assert-ApiWorkshopPathPart $part }
                foreach ($previous in $paths) {
                    if ($previous.StartsWith($relative + '/', [StringComparison]::OrdinalIgnoreCase) -or
                        $relative.StartsWith($previous + '/', [StringComparison]::OrdinalIgnoreCase)) {
                        throw "Overlapping extraction paths: $relative and $previous"
                    }
                }
                if (-not $paths.Add($relative)) { throw "Duplicate extraction path: $relative" }
                $source = Join-Path $root.FullName $relative
                $child = [IO.File]::ReadAllText((Join-Path $source 'info.json'), [Text.Encoding]::UTF8) | ConvertFrom-Json
                if ($child.PSObject.Properties['SteamAppDependencies'] -or $child.PSObject.Properties['APISharedSteamAssets'] -or
                    $child.PSObject.Properties['APISharedExtractMods']) {
                    throw "An extracted child must be an ordinary final plugin root: $relative"
                }
                $target = Join-Path $Plugins ([string]$child.GUID)
                if ((Test-Path -LiteralPath $target) -or -not $targets.Add($target)) { throw "Extraction target already exists: $target" }
                $moves.Add(@{Source=$source; Target=$target})
            }
            $info.PSObject.Properties.Remove('APISharedExtractMods')
            $controls.Add(@{Path=$infoPath; Original=[IO.File]::ReadAllBytes($infoPath); Manifest=$info})
        }
        if (-not $steamApps) { continue }
        if ($steamApps.Value -is [array] -and -not $steamApps.Value.Count) { continue }
        if ((Test-Path -LiteralPath (Join-Path $root.FullName 'SteamAssets')) -or
            @(Get-ChildItem -LiteralPath $root.FullName -Recurse -Force -File | Where-Object { $_.Extension -in @('.dll', '.semod') }).Count) {
            throw "SteamAppDependencies requires a loose client-local asset root without DLLs or nested archives: $infoPath"
        }
        $wrapper = New-ApiWorkshopSteamWrapper $info $infoPath $MinimumAPISharedVersion ''
        if (-not $identities.Add($wrapper.GUID)) { throw "Duplicate Steam wrapper GUID: $($wrapper.GUID)" }
        $steam.Add(@{Path=$infoPath; Root=$root.FullName; Relative=$wrapper.APISharedSteamAssets; Manifest=$wrapper})
    }
    foreach ($archive in Get-ChildItem -LiteralPath $Plugins -Force -File -Filter '*.semod') {
        $info = Read-ApiWorkshopSteamArchive $archive.FullName
        $wrapper = New-ApiWorkshopSteamWrapper $info $archive.FullName $MinimumAPISharedVersion '.semod'
        if (-not $identities.Add([string]$info.GUID) -or -not $identities.Add($wrapper.GUID)) {
            throw "Duplicate Steam package GUID: $($info.GUID)"
        }
        $root = Join-Path $Plugins ([string]$info.GUID)
        if ((Test-Path -LiteralPath $root) -or -not $targets.Add($root)) { throw "Steam wrapper target already exists: $root" }
        $archives.Add(@{Source=$archive.FullName; Root=$root; Manifest=$wrapper})
    }

    $undo = [Collections.Generic.Stack[scriptblock]]::new()
    try {
        foreach ($move in $moves) {
            [IO.Directory]::Move($move.Source, $move.Target)
            $undo.Push({ [IO.Directory]::Move($move.Target, $move.Source) }.GetNewClosure())
        }
        foreach ($gate in $steam) {
            $entries = @(Get-ChildItem -LiteralPath $gate.Root -Force)
            $payload = Join-Path $gate.Root $gate.Relative
            $container = [IO.Path]::GetDirectoryName($payload)
            [void][IO.Directory]::CreateDirectory($container)
            $undo.Push({ [IO.Directory]::Delete($container) }.GetNewClosure())
            [void][IO.Directory]::CreateDirectory($payload)
            $undo.Push({ [IO.Directory]::Delete($payload) }.GetNewClosure())
            foreach ($entry in $entries) {
                $origin = $entry.FullName
                $destination = Join-Path $payload $entry.Name
                if ($entry.PSIsContainer) {
                    [IO.Directory]::Move($origin, $destination)
                    $undo.Push({ [IO.Directory]::Move($destination, $origin) }.GetNewClosure())
                } else {
                    [IO.File]::Move($origin, $destination)
                    $undo.Push({ [IO.File]::Move($destination, $origin) }.GetNewClosure())
                }
            }
            $undo.Push({ [IO.File]::Delete($gate.Path) }.GetNewClosure())
            Write-ApiWorkshopLayoutJson $gate.Path $gate.Manifest
        }
        foreach ($gate in $archives) {
            [void][IO.Directory]::CreateDirectory($gate.Root)
            $archiveRoot = $gate.Root
            $undo.Push({ [IO.Directory]::Delete($archiveRoot) }.GetNewClosure())
            $target = Join-Path $gate.Root $gate.Manifest.APISharedSteamAssets
            $container = [IO.Path]::GetDirectoryName($target)
            [void][IO.Directory]::CreateDirectory($container)
            $undo.Push({ [IO.Directory]::Delete($container) }.GetNewClosure())
            $source = $gate.Source
            [IO.File]::Move($source, $target)
            $undo.Push({ [IO.File]::Move($target, $source) }.GetNewClosure())
            $infoPath = Join-Path $gate.Root 'info.json'
            $undo.Push({ [IO.File]::Delete($infoPath) }.GetNewClosure())
            Write-ApiWorkshopLayoutJson $infoPath $gate.Manifest
        }
        foreach ($control in $controls) {
            $undo.Push({ [IO.File]::WriteAllBytes($control.Path, $control.Original) }.GetNewClosure())
            Write-ApiWorkshopLayoutJson $control.Path $control.Manifest
        }
        & $Complete
    } catch {
        $failure = $_
        $rollbackErrors = @()
        while ($undo.Count) {
            try { & ($undo.Pop()) } catch { $rollbackErrors += $_ }
        }
        if ($rollbackErrors.Count) { throw "Package layout failed: $failure. Staging rollback failed: $($rollbackErrors -join '; ')" }
        throw $failure
    }
}

function New-ApiWorkshopSteamWrapper($Info, [string]$Path, [string]$MinimumAPISharedVersion, [string]$Extension) {
    $guid = [string]$Info.GUID
    Assert-ApiWorkshopPathPart $guid
    if ($guid -in @('APIShared_Serp', '000shcdese') -or -not [Version]::TryParse([string]$Info.Version, [ref]([Version]$null))) {
        throw "Invalid Steam asset identity: $Path"
    }
    if ([version]$MinimumAPISharedVersion -lt [version]'0.84.0') { throw 'Steam asset packages require APIShared 0.84.0 or later.' }
    $apps = $Info.PSObject.Properties['SteamAppDependencies']
    if (-not $apps -or $apps.Value -isnot [array] -or -not $apps.Value.Count -or
        @($apps.Value | Where-Object { ($_ -isnot [int] -and $_ -isnot [long]) -or $_ -lt 1 -or $_ -gt [uint32]::MaxValue }).Count) {
        throw "SteamAppDependencies requires a nonempty array of Steam app IDs: $Path"
    }
    foreach ($property in @('NetworkMode','Manifest')) {
        $field = $Info.PSObject.Properties[$property]
        if ($field -and (($field.Value -isnot [int] -and $field.Value -isnot [long]) -or $field.Value -ne 0)) {
            throw "SteamAppDependencies supports only client-local asset packages: $Path"
        }
    }
    if ($Info.PSObject.Properties['APISharedSteamAssets'] -or $Info.PSObject.Properties['APISharedExtractMods']) {
        throw "A Steam asset payload cannot contain packaging directives: $Path"
    }
    $name = if ($Info.PSObject.Properties['Name'] -and $Info.Name) { [string]$Info.Name } else { $guid }
    $dependencies = [Collections.Generic.List[object]]::new()
    $apiMinimum = [version]$MinimumAPISharedVersion
    $apiMaximum = ''
    $declared = $Info.PSObject.Properties['Dependencies']
    if ($declared -and $declared.Value -isnot [array]) { throw "Invalid dependency list: $Path" }
    $dependencyRows = if ($declared) { $declared.Value }
    foreach ($dependency in $dependencyRows) {
        if (-not $dependency -or -not $dependency.PSObject.Properties['GUID'] -or -not $dependency.GUID) {
            throw "Dependency GUID is missing: $Path"
        }
        if ($dependency.GUID -ne 'APIShared_Serp') {
            $dependencies.Add($dependency)
            continue
        }
        if ($dependency.PSObject.Properties['MinimumVersion'] -and $dependency.MinimumVersion -and
            [version]$dependency.MinimumVersion -gt $apiMinimum) {
            $apiMinimum = [version]$dependency.MinimumVersion
        }
        if ($dependency.PSObject.Properties['MaximumVersion'] -and $dependency.MaximumVersion -and
            (-not $apiMaximum -or [version]$dependency.MaximumVersion -lt [version]$apiMaximum)) {
            $apiMaximum = [string]$dependency.MaximumVersion
        }
    }
    if ($apiMaximum -and [version]$apiMaximum -lt $apiMinimum) { throw "Incompatible APIShared dependency: $Path" }
    $dependencies.Add([ordered]@{GUID='APIShared_Serp'; MinimumVersion=$apiMinimum.ToString(); MaximumVersion=$apiMaximum})
    return [ordered]@{
        GUID=$guid + '.APISharedSteamAssets'; Name=$name; Version=[string]$Info.Version; NetworkMode=0
        Dependencies=$dependencies.ToArray()
        APISharedSteamAssets='SteamAssets/' + $guid + $Extension
    }
}

function Read-ApiWorkshopSteamArchive([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $metadata = $null
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.TrimEnd('/')
            foreach ($part in $name.Split('/')) { Assert-ApiWorkshopPathPart $part }
            if (-not $files.Add($name) -or ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) -or
                [IO.Path]::GetExtension($name) -in @('.dll','.semod')) {
                throw "Unsafe Steam asset archive entry: $name"
            }
            if ($entry.FullName -ceq 'info.json') { $metadata = $entry }
        }
        if (-not $metadata -or $metadata.Length -gt 1MB) { throw "Invalid root info.json in Steam asset archive: $Path" }
        $reader = [IO.StreamReader]::new($metadata.Open(), [Text.Encoding]::UTF8)
        try { return $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } finally { $zip.Dispose() }
}

function Write-ApiWorkshopLayoutJson([string]$Path, $Manifest) {
    $text = ($Manifest | ConvertTo-Json -Depth 100) -replace '\r?\n', "`r`n"
    [IO.File]::WriteAllText($Path, $text + "`r`n", [Text.UTF8Encoding]::new($false))
}

# Offline packaging; runtime uses APIShared.Internal.DependencyFreeJson.
function New-ApiWorkshopInventory {
    param([Parameter(Mandatory)][string]$Directory, [object[]]$LegacyFiles = @())
    $info = [IO.File]::ReadAllText((Join-Path $Directory 'info.json')) | ConvertFrom-Json
    $files = @(Get-ChildItem -LiteralPath $Directory -Recurse -File | Where-Object {
        $_.Name -ne 'apishared-workshop-files.json' -and $_.FullName -notmatch '[\\/](LobbyModSettings|config)[\\/]'
    } | ForEach-Object {
        [ordered]@{ Path = $_.FullName.Substring($Directory.TrimEnd('\').Length).TrimStart('\').Replace('\','/'); Sha256 = (Get-WorkshopFileHash $_.FullName) }
    } | Sort-Object { $_.Path })
    if ($files.Count -eq 0) { throw 'Cannot inventory an empty package.' }
    $record = [ordered]@{ SchemaVersion = 1; Guid = [string]$info.GUID; Version = [string]$info.Version; Files = $files; LegacyFiles = @($LegacyFiles) }
    $path = Join-Path $Directory 'apishared-workshop-files.json'
    $expected = (($record | ConvertTo-Json -Depth 10) -replace "`r?`n", "`r`n") + "`r`n"
    [IO.File]::WriteAllText($path, $expected, [Text.UTF8Encoding]::new($false))
    if ([IO.File]::ReadAllText($path) -cne $expected) { throw 'Inventory write verification failed.' }
    return $record
}

function Set-ApiBootstrapMapPayload {
    param([Parameter(Mandatory)][string]$MapPath, [Parameter(Mandatory)][string]$Stage)
    $Stage=[IO.Path]::GetFullPath($Stage).TrimEnd('\')
    # Keep the native map prefix, replacing template residue with the exact staging inventory.
    Add-Type -AssemblyName System.IO.Compression
    $mapBytes=[IO.File]::ReadAllBytes($MapPath)
    $zipOffset=-1
    for ($index=0; $index -le $mapBytes.Length-4; $index++) {
        if ($mapBytes[$index] -eq 80 -and $mapBytes[$index+1] -eq 75 -and $mapBytes[$index+2] -eq 3 -and $mapBytes[$index+3] -eq 4) { $zipOffset=$index; break }
    }
    if ($zipOffset -lt 0) { throw 'Bootstrap map has no ZIP section.' }
    $zipStream=[IO.MemoryStream]::new()
    try {
        $zip=[IO.Compression.ZipArchive]::new($zipStream,[IO.Compression.ZipArchiveMode]::Create,$true)
        try {
            foreach ($file in Get-ChildItem -LiteralPath $Stage -Recurse -File | Sort-Object FullName) {
                $entry=$zip.CreateEntry($file.FullName.Substring($Stage.Length).TrimStart('\').Replace('\','/'))
                $entryStream=$entry.Open()
                $input=[IO.File]::OpenRead($file.FullName)
                try { $input.CopyTo($entryStream) } finally { $input.Dispose(); $entryStream.Dispose() }
            }
        } finally { $zip.Dispose() }
        $output=[IO.File]::Open($MapPath,[IO.FileMode]::Create,[IO.FileAccess]::Write)
        try { $output.Write($mapBytes,0,$zipOffset); $zipStream.Position=0; $zipStream.CopyTo($output) } finally { $output.Dispose() }
    } finally { $zipStream.Dispose() }
    Assert-ApiWorkshopMap -MapPath $MapPath -Stage $Stage
}

function Assert-ApiWorkshopMap {
    param([string]$MapPath, [string]$Stage)
    Add-Type -AssemblyName System.IO.Compression
    $bytes = [IO.File]::ReadAllBytes($MapPath)
    $offset = -1
    for ($i = 0; $i -le $bytes.Length - 4; $i++) {
        if ($bytes[$i] -eq 80 -and $bytes[$i+1] -eq 75 -and $bytes[$i+2] -eq 3 -and $bytes[$i+3] -eq 4) { $offset = $i; break }
    }
    if ($offset -lt 0) { throw 'Workshop map has no ZIP payload.' }
    $stream = [IO.MemoryStream]::new($bytes, $offset, $bytes.Length-$offset, $false)
    $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        $expected = @(Get-ChildItem -LiteralPath $Stage -Recurse -File | ForEach-Object { $_.FullName.Substring($Stage.Length).TrimStart('\').Replace('\','/') } | Sort-Object)
        $actual = @($zip.Entries | Where-Object Name | ForEach-Object { $_.FullName.Replace('\','/') } | Sort-Object)
        if (($expected -join '|') -cne ($actual -join '|')) { throw 'Workshop map paths differ from staging.' }
        foreach ($entry in $zip.Entries | Where-Object Name) {
            $source = Join-Path $Stage $entry.FullName.Replace('/','\')
            $input = $entry.Open(); $hash = [Security.Cryptography.SHA256]::Create()
            try { $actualHash = [BitConverter]::ToString($hash.ComputeHash($input)).Replace('-','').ToLowerInvariant() }
            finally { $hash.Dispose(); $input.Dispose() }
            if ($actualHash -cne (Get-WorkshopFileHash $source)) { throw "Workshop map hash mismatch: $($entry.FullName)" }
        }
    } finally { $zip.Dispose(); $stream.Dispose() }
}

# Validate published inventories against the final extracted payload, including
# completeness. This runs offline; mods do not need another runtime dependency.
function Assert-ApiWorkshopInventory {
    param([Parameter(Mandatory)][string]$Directory)
    $info = [IO.File]::ReadAllText((Join-Path $Directory 'info.json')) | ConvertFrom-Json
    $inventory = [IO.File]::ReadAllText((Join-Path $Directory 'apishared-workshop-files.json')) | ConvertFrom-Json
    if (-not ($inventory.SchemaVersion -is [int] -or $inventory.SchemaVersion -is [long]) -or $inventory.SchemaVersion -ne 1 -or
        $inventory.Guid -cne $info.GUID -or $inventory.Version -cne $info.Version) { throw 'Inventory identity/schema mismatch.' }
    $expected = @(Get-ChildItem -LiteralPath $Directory -Recurse -File | Where-Object {
        $_.Name -ne 'apishared-workshop-files.json' -and $_.FullName -notmatch '[\\/](LobbyModSettings|config)[\\/]'
    } | ForEach-Object { $_.FullName.Substring($Directory.TrimEnd('\').Length).TrimStart('\').Replace('\','/') } | Sort-Object)
    $actual = @($inventory.Files | ForEach-Object { [string]$_.Path } | Sort-Object)
    if (($actual -join '|') -cne ($expected -join '|') -or $actual.Count -eq 0) { throw 'Inventory paths differ from final payload.' }
    foreach ($record in $inventory.Files) {
        if ([string]$record.Sha256 -cne (Get-WorkshopFileHash (Join-Path $Directory $record.Path.Replace('/','\')))) { throw "Inventory hash mismatch: $($record.Path)" }
    }
}

# Before extraction, accept only this package's GUID directory. Reject ambiguous
# paths even if an archive extractor happens to sanitize them on this machine.
function Assert-ApiWorkshopZipLayout {
    param([Parameter(Mandatory)][string]$ZipPath, [Parameter(Mandatory)][string]$Guid)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($ZipPath)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $prefix = "BepInEx/plugins/$Guid/"
    $toolPrefix = 'BepInEx/tools/APISharedWorkshopPublisher/'
    $bootstrapName = 'BepInEx/patchers/APIShared.DependencyBootstrap.dll'
    $toolEntries = @{}
    try {
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\','/')
            if ($name.Contains(':') -or $name -match '(^|/)\.\.?(/|$)' -or $name.Contains('//') -or
                (($entry.ExternalAttributes -shr 16 -band 0xF000) -eq 0xA000) -or
                -not $seen.Add($name.TrimEnd('/')) -or
                ($entry.Name -and (-not $name.StartsWith($prefix, [StringComparison]::Ordinal) -and
                    -not ($Guid -ceq 'APIShared_Serp' -and ($name.StartsWith($toolPrefix, [StringComparison]::Ordinal) -or $name -ceq $bootstrapName))))) {
                throw "Unsafe or unexpected APIShared ZIP entry: $name"
            }
            if (-not $entry.Name -and $name -notin @('BepInEx/','BepInEx/plugins/',$prefix) -and
                -not ($Guid -ceq 'APIShared_Serp' -and $name -cin @('BepInEx/tools/',$toolPrefix,($toolPrefix+'Locales/'),'BepInEx/patchers/')) -and
                -not $name.StartsWith($prefix, [StringComparison]::Ordinal)) { throw "Unexpected APIShared ZIP directory: $name" }
            if ($entry.Name -and $name.StartsWith($toolPrefix, [StringComparison]::Ordinal)) { $toolEntries.Add($name.Substring($toolPrefix.Length),$entry) }
        }
        if ($seen.Count -eq 0) { throw 'APIShared ZIP has no files.' }
        if ($Guid -ceq 'APIShared_Serp') {
            . (Join-Path $PSScriptRoot 'DependencyBootstrapPackage.ps1')
            Assert-ApiBootstrapZipPair $zip
            . (Join-Path $PSScriptRoot 'PublisherPackage.ps1')
            $allowed=@(Get-ApiPublisherNames)+@('publisher-files.json')
            if ($toolEntries.Count -ne $allowed.Count -or @($toolEntries.Keys | Where-Object { $_ -cnotin $allowed }).Count) { throw 'Incomplete or unexpected ZIP publisher.' }
            $reader=[IO.StreamReader]::new($toolEntries['publisher-files.json'].Open())
            try { $record=$reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            if ($record.SchemaVersion -ne 1 -or $record.Guid -cne 'APISharedWorkshopPublisher' -or @($record.Files).Count -ne $allowed.Count-1) { throw 'Invalid ZIP publisher inventory.' }
            foreach ($name in Get-ApiPublisherNames) {
                $matches=@($record.Files | Where-Object Path -CEQ $name)
                if ($matches.Count -ne 1) { throw 'Ambiguous ZIP publisher inventory.' }
                $input=$toolEntries[$name].Open(); $sha=[Security.Cryptography.SHA256]::Create()
                try { $hash=[BitConverter]::ToString($sha.ComputeHash($input)).Replace('-','').ToLowerInvariant() } finally { $sha.Dispose(); $input.Dispose() }
                if ($hash -cne $matches[0].Sha256) { throw "ZIP publisher hash mismatch: $name" }
            }
        }
    } finally { $zip.Dispose() }
}
