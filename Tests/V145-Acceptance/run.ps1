param([string]$Tag, [string]$Mode='build', [string]$Extra='')
$Extra=($Extra.TrimStart("+")+" "+($args -join " ")).Trim()
$ErrorActionPreference="Stop"
$root=(Resolve-Path "$PSScriptRoot\..\..").Path
if ($Tag -notmatch '^[A-Za-z0-9_-]+$') {throw 'Bad run identifier'}
$project="$PSScriptRoot\scratch\project"
$out="$PSScriptRoot\$Tag"
if($Mode -in 'alu','oldalu','warmalu','feedback') {
    $workload=($Tag -split '-')[1]
    $ref=@{Mix='M250-1';Short='M16-1';Held='Held'}[$workload]
    python "$PSScriptRoot\instrument.py" trial $ref $Tag
    if($LASTEXITCODE) {throw 'Invalid ALU input'}
    if ($Mode -in 'warmalu','feedback') {
        $cold=$Tag -replace '-[A-Za-z]+-(\d+)$', '-alu-$1'
        if ($Mode -eq 'feedback') { $cold="RC6-$workload-alu-1" }
        if ($cold -eq $Tag -or !(Select-String -Path "$PSScriptRoot\$cold\player.log" -SimpleMatch ALU_OK -Quiet)) {
            throw "Missing valid cold trial for $Tag"
        }
        foreach ($part in 'Compiled','LUT') {
            $cache="$PSScriptRoot\$cold\scratch\Projects\32-bit Computer\$part"
            Copy-Item -LiteralPath $cache -Destination "$out\scratch\Projects\32-bit Computer" -Recurse
        }
        $Mode='alu'
    }
} elseif($Mode -eq 'repeat') {
    if(!(Test-Path "$out\cold-opening.csv")) {throw 'Missing first run'}
    $Mode='frame'
} else { New-Item -ItemType Directory -Path $out | Out-Null }
$bin="$project\Builds\Candidate\Sim.exe"
$opts="-batchmode -nographics -simTests ""$out"""
$ok='SIM_TEST_OK'
if ($Mode -in 'build','release','diagnose','alubuild','feedbackbuild','bindingbuild') {
    if (!(Test-Path "$project\Assets")) {
        New-Item -ItemType Directory -Force -Path $project | Out-Null
        foreach ($dir in 'ProjectSettings','Packages','Assets') {Copy-Item -LiteralPath "$root\$dir" -Destination $project -Recurse}
    }
    Get-ChildItem "$root\Assets" -File -Recurse -Filter '*.cs*' | ForEach-Object {
        $rel=$_.FullName.Substring($root.Length+1)
        $hash=(Get-FileHash -LiteralPath $_.FullName).Hash
        $dest=Join-Path $project $rel
        if (!(Test-Path -LiteralPath $dest) -or (Get-FileHash -LiteralPath $dest).Hash -ne $hash) {
            Copy-Item -LiteralPath $_.FullName -Destination $dest
        }
        "$hash  $rel"
    } | Set-Content "$out\source.sha256" -Encoding UTF8
    $method=if ($Mode -eq 'release') {'Release145'} else {'Candidate'}
    if($Mode -in 'diagnose','alubuild','feedbackbuild','bindingbuild') {
        python "$PSScriptRoot\instrument.py" $Mode
        if($LASTEXITCODE){throw 'Instrumentation failed'}
        if($Mode -in 'alubuild','feedbackbuild'){$method='Release'}
    }
    $bin='D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe'
    $opts="-batchmode -quit -projectPath ""$project"" -executeMethod SimulationBuild.$method"
    $ok='Exiting batchmode successfully'
} elseif ($Mode -in 'alu','oldalu') {
    $bin="$project\Builds\ALU\OptDLS.exe"
    if ($Mode -eq 'oldalu') {
        $bin="$root\Tests\V14-ALU\scratch\project\Builds\v1.4\OptDLS.exe"
        if((Get-FileHash "$root\Tests\V14-ALU\scratch\project\Builds\v1.4\OptDLS_Data\Managed\DLS.dll").Hash -ne 'A7B7C5D3865EBE93500F91306038B30D68712EA1774203DF1337E4CC111257F2'){throw 'ALU baseline changed'}
    }
    $opts="-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -aluOut ""$out"""
    $ok='ALU_OK'
} elseif ($Mode -in 'frame','probe','bindingprobe') {
    if($Mode -eq 'bindingprobe') { $bin="$project\Builds\Bindings\Sim.exe" }
    if($Mode -eq 'probe') { $bin="$project\Builds\OS\Sim.exe" }
    $source="$root\Tests\V14-IdleFinal\scratch\Projects\32-bit Computer"
    if (!(Test-Path -LiteralPath $source)) { throw 'Missing fixture' }
    $opts="-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -frameTest ""$out"" ""$source"" -frameChip ""32-bit ALU&Reg"" -showPrefs"
    $ok=if($Extra.Contains('-openingOnly')){'OPENING_TEST_OK'}else{'FRAME_TEST_OK'}
} elseif($Mode -eq 'div') {
    $chips="$root\Tests\V14-IdleFinal\scratch\Projects\32-bit Computer\Chips"
    $preset="$root\Tests\V14-DivF\pairs.bin"
    if(!(Test-Path -LiteralPath $chips) -or !(Test-Path -LiteralPath $preset)) {throw 'Missing DivF fixture'}
    $opts+=" -chips ""$chips"" -divCost ""$preset"""
} elseif($Mode -eq 'baseline') {
    $bin="$root\Builds\Candidate\Sim.exe"
    if((Get-FileHash "$root\Builds\Candidate\Sim_Data\Managed\DLS.dll").Hash -ne '66C3FB5C07662F88DA2E3965EA76CCF21CEB4122EB4AFBE3F19AF6943C90AC90') {throw 'Unexpected v1.4 test player'}
} elseif($Mode -ne 'check') {throw 'Unknown mode'}
$opts+=" $Extra -logFile ""$out\player.log"""
"$bin $opts" | Set-Content "$out\command.txt" -Encoding UTF8
$proc=Start-Process -FilePath $bin -ArgumentList $opts -WindowStyle Hidden -PassThru -WorkingDirectory $root
$proc.WaitForExit()
if($Mode -in 'diagnose','alubuild','feedbackbuild','bindingbuild') {
    python "$PSScriptRoot\instrument.py" reset
    if($LASTEXITCODE){throw 'Could not restore test copy'}
}
if ($proc.ExitCode -ne 0 -or !(Select-String -Path "$out\player.log" -SimpleMatch $ok -Quiet)) {
    Get-Content "$out\player.log" -Tail 22
    throw "Failed $Tag"
}
Write-Output "$Tag OK"
