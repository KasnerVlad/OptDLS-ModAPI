param(
    [string[]]$Versions=@('original','v1','v1.1','v1.2','v1.3'),
    [string]$Series='first',[int]$PairsMin=24,[int]$Seconds=12,[int]$Timeout=360,
    [switch]$Hold,[switch]$Control
)
$ErrorActionPreference='Stop'
$base=$PSScriptRoot
if($Series -notmatch '^[a-zA-Z0-9_-]+$'){throw "Series name"}
foreach($v in $Versions){
    if($v -notin 'original','v1','v1.1','v1.2','v1.3'){throw "Invalid version"}
    $src="$base\scratch\$v"
    $out="$base\$Series-$v"
    $copy="$out\scratch\Projects\32-bit Computer"
    if(Test-Path -LiteralPath $out){throw "Existing measurements $out"}
    New-Item -ItemType Directory -Path $copy | Out-Null
    $fixture=if($Control){'counterfactual'}else{'inputs'}
    $build=if($Hold -or $Control){'Hold'}else{'Builds'}
    Copy-Item -Path "$base\scratch\$fixture\*" -Destination $copy -Recurse
    $log="$out\player.log"
    $cli='-screen-fullscreen 0 -screen-width 1280 -screen-height 720 -force-d3d11 -divOut "{0}" -preset "{1}\scratch\pairs.bin" -pairsMin {2} -seconds {3} -logFile "{4}"' -f $out,$base,$PairsMin,$Seconds,$log
    Write-Output "Starting $v $(Get-Date)"
    $p=Start-Process -FilePath "$src\$build\Test.exe" -ArgumentList $cli -WorkingDirectory $src -WindowStyle Hidden -PassThru
    $memory=New-Object 'System.Collections.Generic.List[string]'
    $memory.Add("elapsed_s,working_set_bytes,private_bytes")
    $timer=[System.Diagnostics.Stopwatch]::StartNew()
    while(!$p.WaitForExit(500) -and $timer.Elapsed.TotalSeconds -lt $Timeout){
        $p.Refresh()
        if(!$p.HasExited){$memory.Add([string]::Format([Globalization.CultureInfo]::InvariantCulture,"{0:F2},{1},{2}",$timer.Elapsed.TotalSeconds,$p.WorkingSet64,$p.PrivateMemorySize64))}
    }
    $memory | Set-Content -Encoding ascii "$out\memory.csv"
    if(!$p.HasExited){
        $p.Kill()
        $p.WaitForExit()
        Write-Warning "Timed out $v"
        continue
    }
    if($p.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -SimpleMatch 'DIV_OK' -Quiet)){
        Write-Warning "Failed $v $($p.ExitCode)"
        continue
    }
    Write-Output "Complete $v $(Get-Date)"
}
