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
  $exe="$project\Builds\Candidate\Sim.exe"
  $options="-batchmode -nographics -simTests ""$dir"" $extra"
  $ok='SIM_TEST_OK'
 }elseif($kind -eq 'frame'){
  $exe="$project\Builds\Candidate\Sim.exe"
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
$latest=$project
$previous="$repo\Builds\Candidate\Sim_Data\Managed\DLS.dll"
if((Get-FileHash $previous).Hash -ne '66C3FB5C07662F88DA2E3965EA76CCF21CEB4122EB4AFBE3F19AF6943C90AC90'){throw 'Baseline changed'}
foreach($trial in 1..21){
 $order=if($trial%2){'V14','RC2'}else{'RC2','V14'}
 foreach($version in $order){
  $project=if($version -eq 'V14'){$repo}else{$latest}
  Invoke-StageTest "Bank-$version-$trial" check '-quiet14'
 }
}
