#Requires -Version 7.4
# Offline end-to-end fixture. Pass a built CLI or let this script build the repo's CLI in scratch.
param([string]$Cli)
$ErrorActionPreference = 'Stop'
$temp = [IO.Directory]::CreateTempSubdirectory('serializer-review-').FullName
$before = Join-Path $temp 'old export'
$after = Join-Path $temp 'new export'
$output = Join-Path $temp 'reviewed packages'
$selection = Join-Path $temp 'selection.json'
$page = '_content/Shop/Order & pickup'
$ids = @(1..4 | ForEach-Object { [guid]::NewGuid().ToString('D') })
$tool = Join-Path $PSScriptRoot 'New-ReviewPackages.ps1'

function Get-FixtureDigest([string]$Root) {
    [string[]]$files = Get-ChildItem -LiteralPath "$Root/_content" -Recurse -File -Force |
        ForEach-Object { [IO.Path]::GetRelativePath($Root,$_.FullName).Replace('\','/') }
    [array]::Sort($files,[StringComparer]::Ordinal)
    $lines = foreach ($path in $files) {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $Root $path))
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() + "  $path"
    }
    $raw = [Text.Encoding]::UTF8.GetBytes(($lines -join [char]10) + [char]10)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($raw)).ToLowerInvariant()
}

function Invoke-Review([string]$Json) {
    [IO.File]::WriteAllText($selection,$Json)
    & $tool -Cli $Cli -Baseline $before -Candidate $after -Selection $selection -Out $output
}

function Assert-Rejected([string]$Json, [string]$Reason) {
    try { $null = Invoke-Review $Json }
    catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        if (Test-Path -LiteralPath $output) { throw 'A rejected review published output.' }
        return
    }
    throw "Expected rejection for $Reason."
}

try {
    if (!$Cli) {
        $project = Join-Path $PSScriptRoot '../../tools/PreparePackage/PreparePackage.csproj'
        dotnet build $project --artifacts-path "$temp/build" -c Release -p:NuGetAudit=false -clp:ErrorsOnly | Out-Host
        if ($LASTEXITCODE) { throw 'Failed to build PreparePackage.' }
        $Cli = Join-Path $temp 'build/bin/PreparePackage/release/PreparePackage.dll'
    }
    $areaId = [guid]::NewGuid()
    $pageId = [guid]::NewGuid()
    foreach ($root in $before,$after) {
        [void][IO.Directory]::CreateDirectory("$root/$page")
        [IO.File]::WriteAllLines("$root/_content/Shop/area.yml", [string[]]@("areaId: $areaId",'name: Shop','sortOrder: 1'))
        [IO.File]::WriteAllLines("$root/$page/page.yml", [string[]]@("pageUniqueId: $pageId",'name: Order & pickup','menuText: Orders'))
        [IO.File]::WriteAllLines("$root/_content/templates.manifest.yml", [string[]]@('- kind: item-type','  path: Swift-v2_Text'))
        [IO.File]::WriteAllBytes("$root/_content/Æ fixture.dat",[byte[]]@(255,0,13,10))
        $numbers = if ($root -eq $before) { 1,2 } else { 1,3,4 }
        foreach ($n in $numbers) {
            $title = if ($root -eq $before) { 'Before' } else { 'After' }
            [IO.File]::WriteAllLines("$root/$page/paragraph-p$n.yml",[string[]]@(
                "paragraphUniqueId: $($ids[$n-1])","sortOrder: $n","header: $title",
                'itemType: Swift-v2_Text','template: TextLeft.cshtml','fields:',"  Title: $title",'  Text: Body'))
        }
    }
    $ops = 'update','delete','create','create'
    $changes = foreach ($n in 1..4) {
        [ordered]@{operation=$ops[$n-1];path="$page/paragraph-p$n.yml";paragraphId=$ids[$n-1]}
    }
    $review = [ordered]@{version=1;areaId=1;baselineSha256=(Get-FixtureDigest $before)
        candidateSha256=(Get-FixtureDigest $after);changes=$changes}
    $json = $review | ConvertTo-Json -Depth 5 -Compress
    Assert-Rejected ($json.Replace('"version":1','"version":2')) 'version'
    Assert-Rejected ($json.Replace('"areaId":1','"areaId":1,"areaId":1')) 'duplicate selection key'
    Assert-Rejected ($json.Replace('"update"','"replace"')) 'invalid or duplicate'
    Assert-Rejected ($json.Replace('paragraph-p4','paragraph-p3')) 'duplicate selection'
    Assert-Rejected ($json.Replace($ids[3],$ids[2])) 'duplicate selection'
    Assert-Rejected ($json.Replace($ids[2],[guid]::NewGuid().ToString('D'))) 'differs from YAML'
    Assert-Rejected ($json.Replace('paragraph-p3','paragraph-p9')) 'missing or unexpected'
    Assert-Rejected ($json.Replace('paragraph-p3','../paragraph-p3')) 'missing or unexpected'
    Assert-Rejected ($json.Replace($review.baselineSha256,('0' * 64))) 'reviewed digest'
    $other = "$before/$page/paragraph-p9.yml"
    Copy-Item -LiteralPath "$after/$page/paragraph-p4.yml" -Destination $other
    $moved = $json.Replace($review.baselineSha256,(Get-FixtureDigest $before))
    Assert-Rejected $moved 'differs from YAML'
    Copy-Item -LiteralPath "$before/$page/paragraph-p1.yml" -Destination $other -Force
    Assert-Rejected ($json.Replace($review.baselineSha256,(Get-FixtureDigest $before))) 'duplicate paragraph ID'
    Remove-Item -LiteralPath $other
    $link = "$after/_content/linked"
    $type = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    [void](New-Item -Path $link -ItemType $type -Target "$before/_content")
    try { Assert-Rejected $json 'Linked content' } finally { Remove-Item -LiteralPath $link -Force }

    # Change an unselected file after the real CLI closes its ZIP to exercise the second digest check.
    $changed = "$after/_content/changed.txt"
    & {
        function Get-FileHash($LiteralPath,$Algorithm) {
            if ([IO.Path]::GetFileName($LiteralPath) -eq 'merge.zip') { [IO.File]::WriteAllText($changed,'drift') }
            Microsoft.PowerShell.Utility\Get-FileHash -LiteralPath $LiteralPath -Algorithm $Algorithm
        }
        Assert-Rejected $json 'reviewed digest'
    }
    Remove-Item -LiteralPath $changed
    $result = (Invoke-Review $json) | ConvertFrom-Json
    if (($result.packages.operation -join ',') -cne 'create,update,delete' -or
        $result.packages[0].changes.Count -ne 2) { throw 'Unexpected grouping.' }
    foreach ($package in $result.packages) {
        if ((Get-FileHash -LiteralPath $package.archive).Hash -ne $package.sha256) { throw 'Wrong ZIP digest.' }
        $zip = [IO.Compression.ZipFile]::OpenRead($package.archive)
        try {
            $selected = @($zip.Entries | Where-Object Name -like 'paragraph-*')
            if ($selected.Count -ne $package.changes.Count) { throw 'Unexpected ZIP payload.' }
            foreach ($change in $package.changes) {
                if (!$zip.GetEntry($change.path)) { throw 'A selected paragraph is absent.' }
            }
        } finally { $zip.Dispose() }
    }
    try { $null = Invoke-Review $json; throw 'Overwrote existing output.' }
    catch { if ($_.Exception.Message -notlike '*fresh output*') { throw } }
    'Review packaging passed. Four selected changes, three verified ZIPs, all negative checks rejected.'
} finally {
    $base = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ([IO.Path]::GetDirectoryName($temp) -eq $base -and [IO.Path]::GetFileName($temp).StartsWith('serializer-review-')) {
        Remove-Item -LiteralPath $temp -Recurse -Force
    }
}
