param(
    [string]$Unity = 'D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe',
    [switch]$BuildReferences,
    [switch]$Ablations,
    [string]$Candidate = 'final'
)
$ErrorActionPreference='Stop'
if($Candidate -notmatch '^[A-Za-z0-9_]+$' -or $Candidate -in 'stable','pre'){ throw 'Invalid name' }
$project=Split-Path $PSScriptRoot
$base=Join-Path $PSScriptRoot 'V13-Regression'

function Invoke-BenchmarkPlayer([string]$program,[string]$arguments) {
    $p=Start-Process -FilePath $program -ArgumentList $arguments -WorkingDirectory $project -WindowStyle Hidden -PassThru
    $p.WaitForExit()
    if($p.ExitCode -ne 0){throw "Exit $($p.ExitCode) $arguments"}
}
if($BuildReferences){
    foreach($v in 'pre','stable'){
        $src=Join-Path $base "scratch\$v"
        Invoke-BenchmarkPlayer $Unity ('-batchmode -quit -projectPath "{0}" -executeMethod SimulationBuild.Build -logFile "{1}\Logs\V13-{2}-build.log"' -f $src,$project,$v)
    }
}
for($i=1;$i -le 7;$i++){
    $versions=@('pre','stable',$Candidate)
    if($Ablations){ $versions=@($Candidate,'noShare','noConflicts','noEvents','noNative','noMixed') }
    if($i%2 -eq 0){[array]::Reverse($versions)}
    foreach($v in $versions){
        $player=if($v -in 'pre','stable'){ Join-Path $base "scratch\$v\Builds\Simulation\Sim.exe" } else { Join-Path $project 'Builds\Simulation\Sim.exe' }
        $label=if($v -in 'pre','stable'){ "$Candidate-$v" } else { $v }
        $option=if($v -like 'no*'){ "-$v" } else { '' }
        $target=Join-Path $base "$label-$i"
        if(Test-Path -LiteralPath $target){ throw "Existing measurement $target" }
        $log=Join-Path $project "Logs\V13-$label-$i.log"
        Invoke-BenchmarkPlayer $player ('-batchmode -nographics -simTests "{0}" -pair13 {1} -logFile "{2}"' -f $target,$option,$log)
        if(!(Select-String -LiteralPath $log -SimpleMatch 'SIM_TEST_OK' -Quiet)){ throw "Incomplete run $label $i" }
    }
}
