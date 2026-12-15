param([string]$UnityPath = 'D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe')
$ErrorActionPreference='Stop'
$base=$PSScriptRoot
$repo=Split-Path (Split-Path $base -Parent) -Parent
$project=Join-Path $base 'scratch\project'
$trials=Import-Csv -LiteralPath "$base\order.csv" -Encoding UTF8
foreach($trial in $trials){
 if(Test-Path -LiteralPath (Join-Path $base $trial.test)){throw "Use a clean test directory. Existing run: $($trial.test)"}
}
if(Test-Path -LiteralPath $project){throw "Use a clean test directory. Existing clone: $project"}
function Invoke-Experiment([string]$name){
 $exe="$project\Builds\v1.4\OptDLS.exe"
 $dir="$base\$name"
 $log="$dir\player.log"
 $cli="-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -aluOut ""$dir"" -logFile ""$log"""
 $ok='ALU_OK'
 if($name -eq 'build'){
  $exe=$UnityPath
  $dir=$base
  $log="$dir\build.log"
  $cli="-batchmode -quit -projectPath ""$project"" -executeMethod SimulationBuild.Release -logFile ""$log"""
  $ok='Exiting batchmode successfully'
 }
 "$exe $cli" | Set-Content "$dir\command.txt" -Encoding UTF8
 $p=Start-Process -FilePath $exe -ArgumentList $cli -WindowStyle Hidden -WorkingDirectory $repo -PassThru
 $p.WaitForExit()
 if($p.ExitCode -ne 0 -or !(Select-String -Path $log -SimpleMatch $ok -Quiet)){Get-Content $log -Tail 14;throw "$name failed"}
 Write-Output "$name OK"
}

python "$base\clone.py"
if($LASTEXITCODE){throw 'Cloning failed'}
python "$base\instrument.py"
if($LASTEXITCODE){throw 'Marker instrumentation failed'}
Invoke-Experiment build
foreach($trial in $trials){
 python "$base\instrument.py" $trial.ref $trial.test $trial.mode
 if($LASTEXITCODE){throw 'Trial preparation failed'}
 Invoke-Experiment $trial.test
}
python "$base\analyze.py"
if($LASTEXITCODE){throw 'Trace comparison failed'}
