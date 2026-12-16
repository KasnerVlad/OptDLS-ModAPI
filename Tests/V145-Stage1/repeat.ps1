param([string]$UnityPath='D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe')
$ErrorActionPreference='Stop'
$base=$PSScriptRoot
$repo=Split-Path (Split-Path $base -Parent) -Parent
$project="$base\scratch\project"
$unity=$UnityPath
if(Test-Path -LiteralPath $project){throw "Use a clean copy of the benchmark. Existing project: $project"}
if(Get-ChildItem -LiteralPath $base -Directory | Where-Object {$_.Name -match '^(Speed-|Profile-|Combined-|Final)'}){throw 'Existing results must be preserved. Use a clean copy.'}
function Invoke-StageTest([string]$name,[string]$kind,[string]$extra=''){
 $dir="$base\$name"
 $ok='Exiting batchmode successfully'
 $exe=$unity
 $options="-batchmode -quit -projectPath ""$project"""
 if($kind -eq 'check'){
  $exe="$project\Builds\Candidate\Sim.exe"
  $options="-batchmode -nographics -simTests ""$dir"" $extra"
  $ok='SIM_TEST_OK'
 }elseif($kind -eq 'alu'){
  $exe="$project\Builds\v1.4\OptDLS.exe"
  $options="-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -aluOut ""$dir"" $extra"
  $ok='ALU_OK'
 }elseif($kind -ne 'init'){
  $options+=" -executeMethod SimulationBuild.$kind"
 }
 if(!(Test-Path -LiteralPath $dir)){New-Item -ItemType Directory -Path $dir | Out-Null}
 $log="$dir\player.log"
 $options+=" -logFile ""$log"""
 "$exe $options" | Set-Content "$dir\command.txt" -Encoding UTF8
 $proc=Start-Process $exe -ArgumentList $options -WindowStyle Hidden -WorkingDirectory $repo -PassThru
 $proc.WaitForExit()
 if($proc.ExitCode -ne 0 -or !(Select-String -SimpleMatch $ok -Path $log -Quiet)){Get-Content $log -Tail 12;throw "$name failed"}
 Write-Output "$name OK"
}

function Build-Experiment([string]$kind){
 python "$base\prepare.py" $kind
 if($LASTEXITCODE){throw "Failed to prepare $kind"}
}
Push-Location $repo
try {
 Build-Experiment init
 Invoke-StageTest Import init
 Build-Experiment profile
 Invoke-StageTest ProfileBuild Release
 python Tests/V145-Stage1/prepare.py trial Held Profile-Held-old
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Held-old alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Profile-Held-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Held-new alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Profile-Short-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Short-new alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Profile-Short-old
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Short-old alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Profile-Mix-old
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Mix-old alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Profile-Mix-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Profile-Mix-new alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Combined-Held-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Combined-Held-new alu ''
 python Tests/V145-Stage1/prepare.py trial M16-1 Combined-Short-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Combined-Short-new alu ''
 python Tests/V145-Stage1/prepare.py trial M250-1 Combined-Mix-new
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Combined-Mix-new alu ''
 Build-Experiment speed
 Invoke-StageTest SpeedBuild Release
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-old-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-old-1 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-new-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-new-1 alu ''
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-old-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-old-1 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-new-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-new-1 alu ''
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-new-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-new-1 alu ''
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-old-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-old-1 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-bus-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-bus-1 alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-bus-1
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-bus-1 alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-new-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-new-2 alu ''
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-old-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-old-2 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-old-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-old-2 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-new-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-new-2 alu ''
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-new-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-new-2 alu ''
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-old-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-old-2 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-bus-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-bus-2 alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-bus-2
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-bus-2 alu '-treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-old-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-old-3 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial M16-1 Speed-Short-new-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Short-new-3 alu ''
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-new-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-new-3 alu ''
 python Tests/V145-Stage1/prepare.py trial M250-1 Speed-Mix-old-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Mix-old-3 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-old-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-old-3 alu '-retainBusCopies -treePerRank'
 python Tests/V145-Stage1/prepare.py trial Held Speed-Held-new-3
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest Speed-Held-new-3 alu ''
 python Tests/V145-Stage1/prepare.py final
 if($LASTEXITCODE){throw 'prepare failed'}
 Invoke-StageTest FinalBuild Candidate
 Invoke-StageTest FinalBus check '-verify145'
 Invoke-StageTest FinalRegression check '-verify14'
 Invoke-StageTest FinalAudit check '-audit'
 python "$base\analyze.py"
 if($LASTEXITCODE){throw 'Trace comparison failed'}
} finally {
 Pop-Location
}
