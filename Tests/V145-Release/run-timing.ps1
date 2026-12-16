$ErrorActionPreference='Stop'
$repo='D:\OptDLS-ModAPI'
$base="$repo\Tests\V145-Release"
$project="$repo\Tests\V145-Stage1\scratch\project"
$unity='D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe'
function Invoke-StageTest([string]$name,[string]$kind,[string]$extra=''){
 $dir="$base\$name"
 $ok='Exiting batchmode successfully'
 $exe=$unity
 $options="-batchmode -quit -projectPath ""$project"""
 if($kind -eq 'check'){
  $exe="$project\Builds\FrameTiming\Sim.exe"
  $options="-batchmode -nographics -simTests ""$dir"" $extra"
  $ok='SIM_TEST_OK'
 }elseif($kind -eq 'frame'){
  $exe="$project\Builds\FrameTiming\Sim.exe"
  $source="$repo\Tests\V14-IdleFinal\scratch\Projects\32-bit Computer"
  $options="-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -frameTest ""$dir"" ""$source"" -frameChip ""32-bit ALU&Reg"" -showPrefs $extra"
  $ok=if($extra.Contains('-openingOnly')){'OPENING_TEST_OK'}else{'FRAME_TEST_OK'}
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
python Tests/V145-Release/prepare.py phases1
if($LASTEXITCODE){throw 'phase setup failed'}
Invoke-StageTest PhaseBuild Candidate
python Tests/V145-Release/prepare.py clean1
if($LASTEXITCODE){throw 'phase cleanup failed'}
Invoke-StageTest PhaseRun frame '-frameInputHz 0 -frameRealTimeSeconds 70 -frameUnlimitedSeconds 130 -latency'
