param(
    [string]$Unity = 'D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe',
    [switch]$Quick,
    [string]$FrameProject,
    [ValidateRange(10,3600)][int]$FrameRealTimeSeconds = 10
)
$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
if ($FrameProject) {
    $FrameProject = (Resolve-Path -LiteralPath $FrameProject).Path
    foreach ($item in 'ProjectDescription.json','Chips\32-bit ALU&Reg.json') {
        if (!(Test-Path -LiteralPath (Join-Path $FrameProject $item) -PathType Leaf)) {
            throw "Missing $item in $FrameProject"
        }
    }
}
$output = Join-Path $PSScriptRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
New-Item -Path $output -ItemType Directory | Out-Null
if (!$Quick) {
    python "$PSScriptRoot\fingerprint.py" $output
    if ($LASTEXITCODE -ne 0) { throw 'Source fingerprint failed' }
}
function Invoke-SimulationProcess([string]$program, [string]$arguments) {
    $process = Start-Process -FilePath $program -WorkingDirectory $project -WindowStyle Hidden -PassThru -ArgumentList $arguments
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "$program exited with $($process.ExitCode). See $output" }
}
Invoke-SimulationProcess $Unity "-batchmode -quit -projectPath `"$project`" -executeMethod SimulationBuild.Build -logFile `"$output\build.log`""
if ($FrameProject) {
    $graphics = '-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11'
    Invoke-SimulationProcess (Join-Path $project 'Builds\Simulation\Sim.exe') "$graphics -frameTest `"$output`" `"$FrameProject`" -frameRealTimeSeconds $FrameRealTimeSeconds -logFile `"$output\player.log`""
    if (!(Select-String -Path "$output\player.log" -SimpleMatch 'FRAME_TEST_OK' -Quiet)) { throw "Incomplete frame test in $output" }
    python "$PSScriptRoot\frame_report.py" $output
    if ($LASTEXITCODE -ne 0) { throw 'Frame verification failed' }
    Write-Output $output
    return
}
$flags = if ($Quick) { '-checksOnly' } else { '-allStages -synthetic -realTime -audit' }
Invoke-SimulationProcess (Join-Path $project 'Builds\Simulation\Sim.exe') "-batchmode -nographics -simTests `"$output`" $flags -logFile `"$output\player.log`""
if (!(Select-String -Path "$output\player.log" -SimpleMatch 'SIM_TEST_OK' -Quiet)) { throw "Incomplete tests in $output" }
if (!$Quick) {
    Invoke-SimulationProcess $Unity "-batchmode -quit -projectPath `"$project`" -executeMethod SimulationBuild.Profile -logFile `"$output\profile-build.log`""
    Invoke-SimulationProcess (Join-Path $project 'Builds\Profiler\Sim.exe') "-batchmode -nographics -simTests `"$output`" -alloc -logFile `"$output\profile.log`""
    if (!(Select-String -Path "$output\profile.log" -SimpleMatch 'SIM_TEST_OK' -Quiet)) { throw "Profiler checks failed in $output" }
    python "$PSScriptRoot\verify.py" $output
    if ($LASTEXITCODE -ne 0) { throw 'Trace verification failed' }
}
Write-Output $output
