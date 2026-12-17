#Requires -Version 7.4
# Offline contract test. No Pester, site, credential or CI account needed.
$ErrorActionPreference='Stop'
$dir=Join-Path ([IO.Path]::GetTempPath()) ("serializer-contract-"+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$archive=Join-Path $dir "test.zip"
[IO.File]::WriteAllText($archive,'fixture')
$identity=[guid]::NewGuid()
$testParams=@{
    Site='https://test.invalid'; Token=(ConvertTo-SecureString 'fixture' -AsPlainText -Force)
    UploadDirectory=$dir;Archive=$archive;Sha256=(Get-FileHash $archive).Hash;AreaId=1
    ExpectedCreates=@($identity);JournalDirectory="$dir/journal"
}
$counter=@{writes=0;previews=0;preserve=$false;fail=$false;unknown=$false}
function Invoke-RestMethod {
    param($Uri,$Body,$Method,$ContentType,$Authentication,$Token,$TimeoutSec,$MaximumRedirection)
    if ($Uri -like '*/PackageUnzip') { return @{model=@{fileCount=2;mode='merge'}} }
    if ($Uri -notlike '*/Deserialize') {throw 'Unexpected request'}
    $dry=($Body|ConvertFrom-Json).IsDryRun
    if($dry){$counter.previews++}else{
        $counter.writes++
        if($counter.unknown){throw 'Lost response'}
    }
    $action=if($counter.preserve){'Preserved'}else{'Created'}
    if($counter.request -and !$counter.preserve){$action=$counter.request}
    if($counter.fail){$action='Updated'}
    $record=[pscustomobject]@{id=$identity;kind='Paragraph';action=$action;reason=$counter.reason}
    $entry=[pscustomobject]@{status='Succeeded';providerType='Content';records=@($record)}
    return @{model=[pscustomobject]@{mode='merge';dryRun=$dry;entryCount=1;totalCreated=[int]($action -eq 'Created')
        totalSkipped=[int]$counter.preserve;totalUpdated=[int]($action -eq 'Updated');totalDeleted=[int]($action -eq 'Deleted');totalFailed=0;entries=@($entry)}}
}
function Assert-Blocked([scriptblock]$Command,[string]$Reason){
    try {& $Command|Out-Null}catch{if($_.Exception.Message -like "*$Reason*"){return};throw}
    throw "Expected rejection for $Reason"
}
$scriptPath="$PSScriptRoot/Invoke-ReviewedMerge.ps1"
try {
    $counter.fail=$true
    Assert-Blocked {& $scriptPath @testParams -Apply} 'create-only'
    $counter.fail=$false
    $counter.reason='Swift may render only one paragraph in this column. Use a separate row.'
    Assert-Blocked {& $scriptPath @testParams -Apply} 'Occupied Swift column'
    $counter.reason=$null
    $null=& $scriptPath @testParams
    if($counter.writes){throw 'Preview attempted a write'}
    $null=& $scriptPath @testParams -Apply
    $counter.preserve=$true
    $repeated=& $scriptPath @testParams -Apply
    if(!$repeated.skipped -or $counter.writes -ne 1){throw 'Duplicate delivery'}
    $testParams.Site='https://another.invalid'
    $counter.preserve=$false
    $counter.unknown=$true
    Assert-Blocked {& $scriptPath @testParams -Apply} 'Lost response'
    Assert-Blocked {& $scriptPath @testParams -Apply} 'Reconcile'
    if($counter.writes -ne 2){throw 'Uncertain write was retried'}
    $counter.unknown=$false
    foreach($op in 'Update','Delete'){
        $testParams.Site="https://$op.invalid"
        $null=$testParams.Remove('ExpectedCreates')
        $null=$testParams.Remove('ExpectedUpdate')
        $null=$testParams.Remove('ExpectedDelete')
        $key="Expected$op"
        $testParams[$key]=$identity
        $oldWrites=$counter.writes
        $counter.request=if($op -eq 'Update'){'Deleted'}else{'Updated'}
        Assert-Blocked {& $scriptPath @testParams -Apply} "Expected one reviewed $op"
        $counter.request="$($op)d"
        $testParams[$key]=[guid]::NewGuid()
        Assert-Blocked {& $scriptPath @testParams -Apply} "Expected one reviewed $op"
        $testParams[$key]=$identity
        $preview=& $scriptPath @testParams
        if($counter.writes -ne $oldWrites -or $preview.skipped){throw 'Wrong operation or target was allowed'}
        $applied=& $scriptPath @testParams -Apply
        $counter.preserve=$true
        $repeated=& $scriptPath @testParams -Apply
        if(!$repeated.skipped -or $repeated.write -or !$applied.write -or $counter.writes -ne ($oldWrites+1)){throw "Bad $op repeat"}
        $testParams[$key]=[guid]::NewGuid()
        Assert-Blocked { & $scriptPath @testParams -Apply } 'recorded approval'
        $counter.preserve=$false
    }
    [IO.File]::AppendAllText($archive,'extra')
    Assert-Blocked {& $scriptPath @testParams -Apply} 'digest'
    'Passed preview, drift, completed rerun, target isolation, lost response, pending retry changed digest, operation and identity guards, update, delete and both repeats.'
}finally{
    $resolved=(Resolve-Path -LiteralPath $dir).Path
    if ($resolved -ceq [IO.Path]::GetFullPath($dir) -and (Split-Path $resolved -Leaf) -match '^serializer-contract-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
