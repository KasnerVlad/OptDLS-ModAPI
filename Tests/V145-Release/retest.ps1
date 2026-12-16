$ErrorActionPreference='Stop'
$repo='D:\OptDLS-ModAPI'
$base="$repo\Tests\V145-Release\Retest"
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
  $exe=if($project -eq $old){"$project\Builds\v1.4\OptDLS.exe"}else{"$project\Builds\AluRC3\OptDLS.exe"}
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
$old="$repo\Tests\V14-ALU\scratch\project"
$oldDll="$old\Builds\v1.4\OptDLS_Data\Managed\DLS.dll"
if ((Get-FileHash $oldDll).Hash -ne 'A7B7C5D3865EBE93500F91306038B30D68712EA1774203DF1337E4CC111257F2'){throw 'Different v1.4 test runner'}
$latest=$project
python Tests/V145-Release/prepare.py aluRC3
if($LASTEXITCODE){throw 'prepare failed'}
Invoke-StageTest AluBuildRC3 Release
foreach($round in 1..14){
 $cases=if($round%2){'Mix','Short','Held'}else{'Held','Short','Mix'}
 $order=if($round%2){'base','new'}else{'new','base'}
 foreach($case in $cases){
  $reference=@{Mix='M250-1';Short='M16-1';Held='Held'}[$case]
  foreach($variant in $order){
   $project=if($variant -eq 'base'){$old}else{$latest}
   $name="$case-$variant-$round"
   python Tests/V145-Release/prepare.py trialRC3 $reference $name
   if($LASTEXITCODE){throw 'prepare failed'}
   Invoke-StageTest $name alu
  }
 }
}
$project=$latest
python Tests/V145-Release/prepare.py restoreRC3
if($LASTEXITCODE){throw 'restore failed'}
