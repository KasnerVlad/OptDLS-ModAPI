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
  $exe="$base\scratch\UiRC3\Trial.exe"
  $options="-batchmode -nographics -simTests ""$dir"" $extra"
  $ok='SIM_TEST_OK'
 }elseif($kind -eq 'frame'){
  $exe="$base\scratch\UiRC3\Trial.exe"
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

$origin="$project\Builds\Simulation"
$copy="$base\scratch\UiRC3"
New-Item -ItemType Directory -Path $copy | Out-Null
foreach($name in 'UnityPlayer.dll','UnityCrashHandler64.exe','D3D12','MonoBleedingEdge'){
 Copy-Item -LiteralPath "$origin\$name" -Destination "$copy\$name" -Recurse
}
Copy-Item -LiteralPath "$origin\Sim.exe" -Destination "$copy\Trial.exe"
Copy-Item -LiteralPath "$origin\Sim_Data" -Destination "$copy\Trial_Data" -Recurse
if((Get-FileHash "$copy\Trial_Data\Managed\DLS.dll").Hash -ne (Get-FileHash "$origin\Sim_Data\Managed\DLS.dll").Hash){throw "Mismatch"}
foreach($trial in 1..7){
 Invoke-StageTest "WindowRC3-$trial" frame '-frameInputHz 0 -unlimitedTrial -frameUnlimitedSeconds 70 -latency'
}
foreach($i in 1..7){
 $name="OpeningRC3-$i"
 Invoke-StageTest $name frame '-openingOnly'
 foreach($file in @('opening.csv','reopen.csv','frames.csv','command.txt','player.log')){
  Copy-Item -LiteralPath "$base\$name\$file" -Destination "$base\$name\cold-$file"
 }
 Invoke-StageTest $name frame '-openingOnly'
}
