#Requires -Version 7.4
<#
Build offline, from two reviewed exports and a downloaded selection. Pass a trusted
PreparePackage.dll with its dependencies. Verify the resulting ZIP hashes before deployment.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Selection,
    [Parameter(Mandatory)][string]$Baseline,
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'

function Get-CheckedPath([string]$Path) {
    $full = [IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path))
    for ($p = $full; $p; $p = [IO.Path]::GetDirectoryName($p)) {
        if ([IO.FileInfo]::new($p).LinkTarget -or
            ([IO.Path]::Exists($p) -and ([IO.File]::GetAttributes($p) -band [IO.FileAttributes]::ReparsePoint))) {
            throw 'Linked paths are not supported.'
        }
    }
    $full
}

function Assert-Keys($Element, [string[]]$Names) {
    $expected = [Collections.Generic.HashSet[string]]::new($Names, [StringComparer]::Ordinal)
    foreach ($property in $Element.EnumerateObject()) {
        if (!$expected.Remove($property.Name)) { throw 'Unexpected or duplicate selection key.' }
    }
    if ($expected.Count) { throw 'Incomplete selection.' }
}

function Read-Tree([string]$Root, [string]$Expected) {
    $files = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new((Get-CheckedPath ([IO.Path]::Combine($Root,'_content')))))
    $size = 0L
    while ($pending.Count) {
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($item in $pending.Pop().EnumerateFileSystemInfos()) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked content is not supported.' }
            if (!$names.Add($item.Name)) { throw 'Duplicate content path.' }
            if ($item -is [IO.DirectoryInfo]) { $pending.Push($item); continue }
            $size += $item.Length
            if ($item.Length -gt 16MB -or $size -gt 256MB -or $files.Count -ge 20000) {
                throw 'Content exceeds the review limits.'
            }
            $path = [IO.Path]::GetRelativePath($Root,$item.FullName).Replace([IO.Path]::DirectorySeparatorChar,'/')
            if (!$path.IsNormalized() -or $path -match '[\\\x00-\x1f]') { throw 'Ambiguous content path.' }
            $files.Add($path,$item.FullName)
        }
    }
    $digest = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        foreach ($path in $files.Keys) {
            $hash = (Get-FileHash -LiteralPath $files[$path] -Algorithm SHA256).Hash.ToLowerInvariant()
            $digest.AppendData([Text.Encoding]::UTF8.GetBytes("$hash  $path" + [char]10))
        }
        if ([Convert]::ToHexString($digest.GetHashAndReset()).ToLowerInvariant() -cne $Expected) {
            throw 'Content tree differs from the reviewed digest.'
        }
    } finally { $digest.Dispose() }
    return $files
}

function Get-ParagraphId([string]$File) {
    $stream = [YamlDotNet.RepresentationModel.YamlStream]::new()
    $reader = [IO.File]::OpenText($File)
    try { $stream.Load($reader) } finally { $reader.Dispose() }
    if ($stream.Documents.Count -ne 1) { throw 'Expected one YAML document.' }
    $key = [YamlDotNet.RepresentationModel.YamlScalarNode]::new('paragraphUniqueId')
    [guid]::Parse($stream.Documents[0].RootNode.Children[$key].Value)
}

function Get-ParagraphIndex($Files) {
    $index = [Collections.Generic.Dictionary[guid,string]]::new()
    foreach ($path in $Files.Keys) {
        if ($path -cnotmatch '/paragraph-[^/]+\.yml$') { continue }
        $id = Get-ParagraphId $Files[$path]
        if ($id -eq [guid]::Empty -or !$index.TryAdd($id,$path)) { throw 'Missing or duplicate paragraph ID.' }
    }
    return $index
}

$Cli = Get-CheckedPath $Cli
$Selection = Get-CheckedPath $Selection
$Baseline = Get-CheckedPath $Baseline
$Candidate = Get-CheckedPath $Candidate
$Out = Get-CheckedPath $Out
if ([IO.Path]::Exists($Out)) { throw 'Use a fresh output directory.' }
foreach ($root in $Baseline,$Candidate) {
    $content = [IO.Path]::Combine($root,'_content')
    if ($Out -eq $content -or $Out.StartsWith($content + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Output must be outside both content trees.'
    }
}
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$yaml = Get-CheckedPath ([IO.Path]::Combine([IO.Path]::GetDirectoryName($Cli),'YamlDotNet.dll'))
# Load from bytes to leave the CLI directory removable on Windows.
if (!('YamlDotNet.RepresentationModel.YamlStream' -as [type])) {
    [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($yaml))
}
$doc = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($Selection))
try {
    $review = $doc.RootElement
    Assert-Keys $review @('version','areaId','baselineSha256','candidateSha256','changes')
    if ($review.GetProperty('version').GetInt32() -ne 1) { throw 'Unsupported review version.' }
    $area = $review.GetProperty('areaId').GetInt32()
    $beforeHash = $review.GetProperty('baselineSha256').GetString()
    $afterHash = $review.GetProperty('candidateSha256').GetString()
    if ($area -lt 1 -or !$review.GetProperty('changes').GetArrayLength()) { throw 'Select an area and at least one change.' }
    $before = Read-Tree $Baseline $beforeHash
    $after = Read-Tree $Candidate $afterHash
    $oldIds = Get-ParagraphIndex $before
    $newIds = Get-ParagraphIndex $after
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $ids = [Collections.Generic.HashSet[guid]]::new()
    $changes = foreach ($item in $review.GetProperty('changes').EnumerateArray()) {
        Assert-Keys $item @('operation','path','paragraphId')
        $op = $item.GetProperty('operation').GetString()
        $path = $item.GetProperty('path').GetString()
        $id = $item.GetProperty('paragraphId').GetGuid()
        if ($op -cnotin 'create','update','delete' -or $id -eq [guid]::Empty -or
            $path -cnotmatch '^_content/(?:[^/\\]+/){2,}paragraph-(?:c[0-9]+-[0-9]+|p[0-9]+(?:-[a-f0-9]{6})?)\.yml$' -or
            !$paths.Add($path) -or !$ids.Add($id)) { throw 'Invalid or duplicate selection.' }
        # Resolve only paths indexed from disk. Never join an unchecked selection to a root.
        if ($before.ContainsKey($path) -ne ($op -ne 'create') -or $after.ContainsKey($path) -ne ($op -ne 'delete')) {
            throw 'Missing or unexpected paragraph for the selected operation.'
        }
        # A rename cannot become a create or delete by choosing a different file.
        if (($op -eq 'create' -and $oldIds.ContainsKey($id)) -or ($op -eq 'delete' -and $newIds.ContainsKey($id)) -or
            ($op -ne 'create' -and $oldIds[$id] -cne $path) -or ($op -ne 'delete' -and $newIds[$id] -cne $path)) {
            throw 'Selection paragraph ID differs from YAML.'
        }
        [pscustomobject]@{operation=$op;path=$path;paragraphId=$id}
    }
} finally { $doc.Dispose() }

$parent = [IO.Path]::GetDirectoryName($Out)
$stage = [IO.Path]::Combine($parent,'.serializer-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stage)
try {
    $jobs = @()
    $creates = @($changes | Where-Object operation -eq create)
    if ($creates.Count) { $jobs += ,$creates }
    foreach ($change in $changes) { if ($change.operation -ne 'create') { $jobs += ,@($change) } }
    $index = 0
    $packages = foreach ($job in $jobs) {
        $op = $job[0].operation
        $name = if ($op -eq 'create') { 'create' } else { '{0}-{1:D4}' -f $op,(++$index) }
        $dir = [IO.Path]::Combine($stage,$name)
        $arguments = @($Cli,'--root',$Candidate,'--area-id',$area,'--out',$dir)
        if ($op -ne 'create') { $arguments += @('--operation',$op,'--baseline',$Baseline) }
        foreach ($change in $job) { $arguments += @('--select',$change.path) }
        $start = [Diagnostics.ProcessStartInfo]::new($dotnet)
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.StandardOutputEncoding = [Text.Encoding]::UTF8
        $start.CreateNoWindow = $true
        foreach ($argument in $arguments) { $start.ArgumentList.Add([string]$argument) }
        $process = [Diagnostics.Process]::Start($start)
        try {
            $json = $process.StandardOutput.ReadToEnd()
            $process.WaitForExit()
            if ($process.ExitCode) { throw "PreparePackage rejected $name." }
        } finally { $process.Dispose() }
        $result = $json | ConvertFrom-Json
        $zip = [IO.Path]::Combine($dir,'merge.zip')
        $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($result.sha256 -cne $digest -or $result.selected.Count -ne $job.Count -or
            ($op -eq 'create' -and $null -ne $result.paragraphChange) -or
            ($op -ne 'create' -and ($result.paragraphChange.operation -cne $op -or
                $result.paragraphChange.path -cne $job[0].path -or
                $result.paragraphChange.paragraphId -ne $job[0].paragraphId.ToString('D')))) {
            throw 'Unexpected package result.'
        }
        foreach ($change in $job) {
            if ($change.path -cnotin $result.selected) { throw 'Unexpected package selection.' }
            if ((Get-ParagraphId ([IO.Path]::Combine($dir,'merge',$change.path))) -ne $change.paragraphId) {
                throw 'Packaged paragraph ID differs from selection.'
            }
        }
        [pscustomobject]@{operation=$op;archive=[IO.Path]::Combine($Out,$name,'merge.zip')
            sha256=$digest;changes=$job;dependencies=$result.dependencies}
    }
    $null = Read-Tree $Baseline $beforeHash
    $null = Read-Tree $Candidate $afterHash
    [IO.Directory]::Move($stage,$Out)
    [ordered]@{version=1;areaId=$area;baselineSha256=$beforeHash;candidateSha256=$afterHash;packages=@($packages)} |
        ConvertTo-Json -Depth 8
} finally {
    if ([IO.Directory]::Exists($stage) -and [IO.Path]::GetDirectoryName($stage) -ceq $parent -and
        [IO.Path]::GetFileName($stage) -cmatch '^\.serializer-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
