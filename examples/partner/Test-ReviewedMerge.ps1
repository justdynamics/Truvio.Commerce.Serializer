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
    if($counter.fail){$action='Updated'}
    $record=[pscustomobject]@{id=$identity;kind='Paragraph';action=$action}
    $entry=[pscustomobject]@{status='Succeeded';providerType='Content';records=@($record)}
    return @{model=[pscustomobject]@{mode='merge';dryRun=$dry;totalCreated=[int](!$counter.preserve)
        totalUpdated=[int]$counter.fail;totalDeleted=0;totalFailed=0;entries=@($entry)}}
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
    [IO.File]::AppendAllText($archive,'extra')
    Assert-Blocked {& $scriptPath @testParams -Apply} 'digest'
    'Passed preview, drift, completed rerun, target isolation, lost response, pending retry and changed digest.'
}finally{
    $resolved=(Resolve-Path -LiteralPath $dir).Path
    if ($resolved -ceq [IO.Path]::GetFullPath($dir) -and (Split-Path $resolved -Leaf) -match '^serializer-contract-[a-f0-9]{32}$'){
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
