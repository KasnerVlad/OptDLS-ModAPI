$ErrorActionPreference='Stop'
$dir='D:\OptDLS-ModAPI\Tests\V15-Tree64'
$project="$dir\scratch\project"
$unity='D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe'
function Invoke-MaskTrial([string]$name,[string]$exe,[string]$flags,[string]$success){
 $log="$dir\$name.log"
 $options="$flags -logFile ""$log"""
 "$exe $options" | Set-Content -Encoding utf8 "$dir\$name-command.txt"
 $player=Start-Process -FilePath $exe -ArgumentList $options -WindowStyle Hidden -PassThru -WorkingDirectory $project
 if(!$player.WaitForExit(480000)){throw "Timeout in $name"}
 if($player.ExitCode -ne 0 -or !(Select-String -Path $log -SimpleMatch $success -Quiet)){Get-Content $log -Tail 14;throw "Failed $name"}
 Write-Output "$name OK"
}
Invoke-MaskTrial BuildQueues $unity "-batchmode -quit -projectPath ""$project"" -executeMethod SimulationBuild.Release" 'Exiting batchmode successfully'
foreach($trial in 1..7){
 $cases=if($trial%2){'Mix','Short'}else{'Short','Mix'}
 foreach($case in $cases){
  $ref=if($case -eq 'Mix'){'M250-1'}else{'M16-1'}
  $order=if(($trial%2 -eq 1) -eq ($case -eq 'Mix')){'direct','batch'}else{'batch','direct'}
  foreach($mode in $order){
   $name="$case-$mode-$trial"
   python Tests/V15-Tree64/coalesce.py $ref $name
   if($LASTEXITCODE){throw 'prepare trial failed'}
   $extra=if($mode -eq 'batch'){'-batchMarks'}else{''}
   Invoke-MaskTrial $name "$project\Builds\Queues\OptDLS.exe" "-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -aluOut ""$dir\$name"" $extra" 'ALU_OK'
  }
 }
}
