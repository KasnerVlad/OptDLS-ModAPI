# Run from the repository root against the v1.4 SIM_TEST player.
param(
    [ValidateSet('Graphics','Paired','Opening','Alloc','All')][string]$Stage='All',
    [string]$Fixture='Tests\V14-IdleFinal\scratch\Projects\32-bit Computer'
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
$sim=Join-Path $root 'Builds\Simulation\Sim.exe'
$project=(Resolve-Path -LiteralPath $Fixture).Path
function Invoke-Player14([string]$player,[string]$tag,[string]$extra,[string]$status='SIM_TEST_OK') {
    $out=Join-Path $root "Tests\V14-$tag"
    $log=Join-Path $root "Logs\V14-$tag.log"
    if(Test-Path -LiteralPath "$out\command.txt"){throw "Existing run $tag"}
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $cli=if($status -eq 'DIV_OK'){
        '-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -divOut "{0}" -preset "{1}\Tests\V14-DivF\pairs.bin" {2} -logFile "{3}"' -f $out,$root,$extra,$log
    }else{
        '-batchmode -nographics -simTests "{0}" {1} -logFile "{2}"' -f $out,$extra,$log
    }
    "$player $cli" | Set-Content -LiteralPath "$out\command.txt" -Encoding UTF8
    $dll=Join-Path (Split-Path $player) (([IO.Path]::GetFileNameWithoutExtension($player))+'_Data\Managed\DLS.dll')
    Get-FileHash -Algorithm SHA256 -LiteralPath $player,$dll | Export-Csv -NoTypeInformation -Encoding UTF8 "$out\player.csv"
    $p=Start-Process -FilePath $player -ArgumentList $cli -WorkingDirectory $root -WindowStyle Hidden -PassThru
    $p.WaitForExit()
    if($p.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -SimpleMatch $status -Quiet)){throw "Failed $tag, see $log"}
    Write-Output "$tag OK"
}
if($Stage -in 'Graphics','All'){
    $player=Join-Path $root 'Tests\V14-Graphics\scratch\project\Builds\v1.4\OptDLS.exe'
    foreach($version in 'Previous','Current'){
        Invoke-Player14 $player "Graphics$($version)Pairs" '-pairsMin 1000 -seconds 0' 'DIV_OK'
        Invoke-Player14 $player "Graphics$($version)Hold" '-pairsMin 24 -seconds 0 -hold' 'DIV_OK'
    }
}
if($Stage -in 'Opening','All'){
    & "$PSScriptRoot\Openings.ps1" -FrameProject $project -Runs 7 -Name 'V14-OpeningFinal' -Candidate
    python Tests/opening_report.py Tests/V14-OpeningFinal
    if($LASTEXITCODE -ne 0){throw 'Invalid opening traces'}
}
if($Stage -in 'Alloc','All'){
    Invoke-Player14 (Join-Path $root 'Builds\Profiler\Sim.exe') Allocation '-alloc'
    Invoke-Player14 $sim Windows '-variants13'
}
if($Stage -in 'Paired','All'){
    $stable=Join-Path $root 'Tests\V13-Regression\scratch\stable\Builds\Simulation\Sim.exe'
    for($i=1;$i -le 7;$i++){
        $cases=@('v12','v14')
        if($i%2 -eq 0){[array]::Reverse($cases)}
        foreach($v in $cases){
            $player=if($v -eq 'v12'){$stable}else{$sim}
            Invoke-Player14 $player "Pair-$v-$i" '-pair13'
        }
    }
}
