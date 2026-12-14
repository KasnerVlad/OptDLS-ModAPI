param(
    [Parameter(Mandatory=$true)][string]$FrameProject,
    [ValidateRange(1,50)][int]$Runs=7,
    [switch]$Candidate,
    [string]$Name = ('Open-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
)
$ErrorActionPreference='Stop'
if ($Name -notmatch '^[A-Za-z0-9_-]+$') { throw 'Invalid measurement name' }
$root=Split-Path $PSScriptRoot
$player=if ($Candidate) { Join-Path $root 'Builds\Candidate\Sim.exe' } else { Join-Path $root 'Builds\Simulation\Sim.exe' }
if (!(Test-Path -LiteralPath $player -PathType Leaf)) { throw "Build the test Player first: $player" }
$source=(Resolve-Path -LiteralPath $FrameProject).Path
if (!(Test-Path -LiteralPath (Join-Path $source 'Chips\32-bit ALU&Reg.json'))) { throw 'Missing fixture' }
$out=Join-Path $PSScriptRoot $Name
New-Item -ItemType Directory -Path $out | Out-Null
for ($i=1; $i -le $Runs; $i++) {
    $trial=Join-Path $out ('Trial'+$i)
    foreach ($phase in 'cold','warm') {
        $log=Join-Path $root "Logs\$Name-$i-$phase.log"
        $arguments='-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -openingOnly -frameTest "{0}" "{1}" -logFile "{2}"' -f $trial,$source,$log
        $p=Start-Process -FilePath $player -ArgumentList $arguments -WindowStyle Hidden -WorkingDirectory $root -PassThru
        if (!$p.WaitForExit(120000)) { throw "Player timeout. See $log" }
        if ($p.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -SimpleMatch 'OPENING_TEST_OK' -Quiet)) { throw "Check $log" }
        foreach ($file in 'opening.csv','reopen.csv','frames.csv') {
            Copy-Item -LiteralPath (Join-Path $trial $file) -Destination (Join-Path $trial "$phase-$file")
        }
        foreach ($kind in 'opening','reopen') {
            $record=Import-Csv -LiteralPath (Join-Path $trial "$kind.csv")
            $record | Select-Object @{Name='trial';Expression={$i}},@{Name='phase';Expression={$phase}},@{Name='kind';Expression={$kind}},* |
                Export-Csv -Path (Join-Path $out 'runs.csv') -NoTypeInformation -Append -Encoding UTF8
        }
    }
}
Write-Output $out
