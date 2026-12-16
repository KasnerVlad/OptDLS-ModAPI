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
Invoke-MaskTrial Build $unity "-batchmode -quit -projectPath ""$project"" -executeMethod SimulationBuild.Release" 'Exiting batchmode successfully'
foreach($case in 'Mix','Short'){
 $extra=if($case -eq 'Mix'){'-measureMasks'}else{''}
 Invoke-MaskTrial $case "$project\Builds\v1.4\OptDLS.exe" "-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -aluOut ""$dir\$case"" $extra" 'ALU_OK'
}
