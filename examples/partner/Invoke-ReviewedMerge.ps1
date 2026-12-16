#Requires -Version 7.4
<#
Preview by default. Use a protected job to supply the reviewed SHA-256, expected new
identities and -Apply. The journal must survive replacement of the build agent.
Run under the partner's exclusive deployment lock for this site. The upload folder
is a trusted mount of Files/System/Serializer/Upload on this target.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$Site,
    [Parameter(Mandatory)][securestring]$Token,
    [Parameter(Mandatory)][string]$UploadDirectory,
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$Sha256,
    [Parameter(Mandatory)][int]$AreaId,
    [Parameter(Mandatory)][guid[]]$ExpectedCreates,
    [Parameter(Mandatory)][string]$JournalDirectory,
    [switch]$Apply
)
$ErrorActionPreference='Stop'
if ($Site.Scheme -ne 'https' -or $Site.UserInfo -or $Site.Query -or $Site.Fragment -or
    $Site.AbsolutePath -ne '/' -or $AreaId -lt 1) { throw 'Use a clean HTTPS origin and a positive area ID.' }
if ((Get-FileHash -LiteralPath $Archive).Hash -ne $Sha256) { throw 'Archive differs from approved digest.' }
$sha=$Sha256.ToLowerInvariant()
$target=$Site.GetLeftPart([UriPartial]::Authority)
$hostId=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($target)))
$dir=Join-Path $JournalDirectory $hostId
[void][IO.Directory]::CreateDirectory($dir)
$receipt=Join-Path $dir "$sha.json"
$ids=@($ExpectedCreates | ForEach-Object { $_.ToString('D') } | Sort-Object -Unique)
if (!$ids.Count -or $ids.Count -ne $ExpectedCreates.Count) { throw 'Expected unique record identifiers.' }

function Invoke-SerializerCommand([string]$Command, $Body) {
    $answer=Invoke-RestMethod "$target/Admin/Api/$Command" -Method Post -Body ($Body | ConvertTo-Json -Compress) -ContentType application/json -Authentication Bearer -Token $Token -TimeoutSec 180 -MaximumRedirection 0
    if (!$answer.model -or $answer.exception -or $answer.model.errors.Count -or $answer.model.quarantinedWarnings.Count) {
        throw "Serializer rejected $Command. Check the target log."
    }
    return $answer.model
}
function Assert-ReviewedResult($Result,[bool]$Dry,[bool]$Done) {
    if ($Result.mode -ne 'merge' -or $Result.dryRun -isnot [bool] -or $Result.dryRun -ne $Dry -or
        $Result.totalFailed -ne 0 -or $Result.totalDeleted -ne 0 -or $Result.totalUpdated -ne 0 -or
        !$Result.entries.Count -or @($Result.entries | Where-Object { $_.status -ne 'Succeeded' -or $_.providerType -ne 'Content' }).Count) {
        throw 'Only a successful, create-only content merge is allowed.'
    }
    $records=@($Result.entries | ForEach-Object { $_.records })
    if (!$records.Count -or @($records | Where-Object { $_.action -notin 'Created','Preserved' }).Count) {
        throw 'Missing or unexpected actions.'
    }
    $create=@($records | Where-Object action -eq 'Created')
    $selected=@($records | Where-Object { $_.kind -in 'Paragraph','GridRow' -and ($_.action -eq 'Created' -or $Done) } | ForEach-Object {[guid]$_.id} | ForEach-Object {$_.ToString('D')} | Sort-Object -Unique)
    if ($create.Count -ne $Result.totalCreated -or ($Done -and $create.Count) -or
        (!$Done -and $create.Count -ne $ids.Count) -or (Compare-Object $ids @($selected | Where-Object {$_ -in $ids}))) {
        throw 'Expected identities or actions changed. Review this target again.'
    }
    return @($records | ForEach-Object {"$($_.kind)/$($_.id)/$($_.action)"} | Sort-Object)
}
function Save-ReleaseState($State) {
    $tmp="$receipt.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($tmp,($State|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
    [IO.File]::Move($tmp,$receipt,$true)
}

$lock=[IO.File]::Open((Join-Path $dir 'target.lock'),'OpenOrCreate','ReadWrite','None')
try {
    # A pending write for any release blocks the next one on this target.
    foreach($file in Get-ChildItem -LiteralPath $dir -Filter '*.json' -File) {
        $prior=Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        if ($prior.target -cne $target -or $prior.sha -cne $file.BaseName -or $prior.status -cne 'complete') {
            throw 'Reconcile the previous release with command history and stored values before resuming.'
        }
    }
    $done=Test-Path -LiteralPath $receipt
    $uploadName="review-$sha.zip"
    $uploaded=Join-Path $UploadDirectory $uploadName
    if (!(Test-Path -LiteralPath $uploaded)) { [IO.File]::Copy((Get-Item -LiteralPath $Archive).FullName,$uploaded,$false) }
    if ((Get-FileHash -LiteralPath $uploaded).Hash -ne $sha) { throw 'Uploaded bytes differ from review.' }
    $unzip=Invoke-SerializerCommand PackageUnzip @{Mode='merge';FilePath=$uploadName;AreaId=$AreaId}
    if (!$unzip.fileCount -or $unzip.mode -ne 'merge') { throw 'Unexpected unzip response.' }
    $preview=Invoke-SerializerCommand Deserialize @{Mode='merge';IsDryRun=$true;StrictMode=$true}
    $actions=@(Assert-ReviewedResult $preview $true $done)
    $output=[ordered]@{target=$target;sha=$sha;skipped=$done;preview=$preview;write=$null}
    if ($Apply -and !$done) {
        $state=[ordered]@{target=$target;sha=$sha;started=[DateTimeOffset]::UtcNow.ToString('o');status='pending';actions=$actions}
        Save-ReleaseState $state
        $output.write=Invoke-SerializerCommand Deserialize @{Mode='merge';IsDryRun=$false;StrictMode=$true}
        $observed=@(Assert-ReviewedResult $output.write $false $false)
        if (Compare-Object $actions $observed) { throw 'Write disagrees with preview. Reconcile.' }
        $state.status='complete'
        $state.completed=[DateTimeOffset]::UtcNow.ToString('o')
        Save-ReleaseState $state
    }
    [pscustomobject]$output
} finally { $lock.Dispose() }
