param([string]$Prefix='RC4', [string]$Suite='open', [int]$Count=7)
$ErrorActionPreference='Stop'
$run=Join-Path $PSScriptRoot 'run.ps1'
if ($Suite -eq 'open') {
    foreach($i in 1..$Count) {
        $tag="$Prefix-Open-$i"
        & $run $tag frame '+-openingOnly'
        $cold="$PSScriptRoot\$tag"
        foreach ($f in 'opening.csv','reopen.csv','frames.csv','command.txt','player.log') {
            Copy-Item -LiteralPath "$cold\$f" -Destination "$cold\cold-$f"
        }
        & $run $tag repeat '+-openingOnly'
    }
} elseif ($Suite -eq 'frames') {
    foreach ($i in 1..$Count) {
        & $run "$Prefix-Window-$i" frame '+-frameInputHz 0 -unlimitedTrial -frameUnlimitedSeconds 70 -latency'
    }
} elseif ($Suite -eq 'long') {
    & $run "$Prefix-Long" frame '+-frameInputHz 0 -unlimitedTrial -frameUnlimitedSeconds 1810 -latency'
} elseif ($Suite -eq 'bank') {
    foreach ($i in 1..$Count) {
        $modes=if ($i%2) {'baseline','check'} else {'check','baseline'}
        foreach ($mode in $modes) { & $run "$Prefix-Bank-$mode-$i" $mode '+-quiet14' }
    }
} elseif ($Suite -eq 'alu') {
    foreach ($i in 1..$Count) {
        $modes=if ($i%2) {'oldalu','alu'} else {'alu','oldalu'}
        foreach($case in 'Mix','Short','Held') {
            foreach ($mode in $modes) { & $run "$Prefix-$case-$mode-$i" $mode }
        }
    }
} else {throw 'Unknown series'}
