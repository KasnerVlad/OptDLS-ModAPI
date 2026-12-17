param([string]$Prefix='RC4', [string]$Suite='open', [int]$Count=7, [int]$StartAt=1)
$ErrorActionPreference='Stop'
$run=Join-Path $PSScriptRoot 'run.ps1'
if ($Suite -in 'open','openlegacy') {
    $openingArgs=if($Suite -eq 'openlegacy') {'+-openingOnly -bindLutSlots'} else {'+-openingOnly'}
    foreach($i in 1..$Count) {
        $tag="$Prefix-Open-$i"
        & $run $tag frame $openingArgs
        $cold="$PSScriptRoot\$tag"
        foreach ($f in 'opening.csv','reopen.csv','frames.csv','command.txt','player.log') {
            Copy-Item -LiteralPath "$cold\$f" -Destination "$cold\cold-$f"
        }
        & $run $tag repeat $openingArgs
    }
} elseif ($Suite -eq 'frames') {
    foreach ($i in 1..$Count) {
        & $run "$Prefix-Window-$i" frame '+-frameInputHz 0 -unlimitedTrial -frameUnlimitedSeconds 70 -latency'
    }
} elseif ($Suite -eq 'long') {
    & $run "$Prefix-Long" frame '+-frameInputHz 0 -unlimitedTrial -frameUnlimitedSeconds 1810 -latency'
} elseif ($Suite -eq 'bank') {
    foreach ($i in $StartAt..$Count) {
        $modes=if ($i%2) {'baseline','check'} else {'check','baseline'}
        foreach ($mode in $modes) { & $run "$Prefix-Bank-$mode-$i" $mode '+-quiet14' }
    }
} elseif ($Suite -eq 'slots') {
    foreach ($i in $StartAt..$Count) {
        $modes=if ($i%2) {'slotalu','legacyalu'} else {'legacyalu','slotalu'}
        foreach ($case in 'Mix','Short') {
            foreach ($m in $modes) {
                $tag="$Prefix-$case-$m-$i"
                if($m -eq 'legacyalu') { & $run $tag feedback '+-bindLutSlots' }
                else { & $run $tag feedback }
            }
        }
    }
} elseif ($Suite -eq 'feedbackab') {
    # Keep the active program identical. Alternate the A/B order, rotating
    # the position of the pre-existing v1.4 reference Player.
    foreach ($i in $StartAt..$Count) {
        $modes=if ($i%2) {'onalu','offalu'} else {'offalu','onalu'}
        $order=[System.Collections.Generic.List[string]]::new()
        foreach($m in $modes) { $order.Add($m) }
        $order.Insert(($i-1)%3,'oldalu')
        foreach ($case in 'Mix','Short') {
            foreach ($m in $order) {
                $tag="$Prefix-$case-$m-$i"
                if($m -eq 'oldalu') { & $run $tag oldalu }
                elseif($m -eq 'offalu') { & $run $tag feedback '+-noTransitions' }
                else { & $run $tag feedback }
            }
        }
    }
} elseif ($Suite -eq 'feedback') {
    foreach ($i in $StartAt..$Count) {
        $modes=if ($i%2) {'left','right'} else {'right','left'}
        foreach ($case in 'Mix','Short') {
            foreach ($mode in $modes) {
                $flags=if ($mode -eq 'left') {'+-flipFeedback'} else {'+-flipFeedback -reverseFeedback'}
                & $run "$Prefix-$case-$mode-$i" feedback $flags
            }
        }
    }
} elseif ($Suite -eq 'warmalu') {
    foreach ($i in $StartAt..$Count) {
        foreach($case in 'Mix','Short','Held') {
            & $run "$Prefix-$case-alu-$i" alu
            & $run "$Prefix-$case-warmalu-$i" warmalu
        }
    }
} elseif ($Suite -in 'cachepath','reversepath') {
    foreach ($i in $StartAt..$Count) {
        $modes=if ($i%2) {'bindalu','directalu'} else {'directalu','bindalu'}
        if($Suite -eq 'reversepath') { [array]::Reverse($modes) }
        foreach($variant in $modes) {
            $flags=if($variant -eq 'bindalu') {'+-bindImages'} else {''}
            $name=if($Suite -eq 'reversepath') {"reverse$variant"} else {$variant}
            & $run "$Prefix-Short-$name-$i" warmalu $flags
        }
    }
} elseif ($Suite -eq 'switches') {
    # Use the same saved cache as the warm run. Rotate order across seven complete cycles.
    $variants=[ordered]@{
        plainalu='+-noArrangeBits -noLaneGroups'
        layoutalu='+-noLaneGroups'
        groupalu='+-noArrangeBits'
        fullalu=''
        routesalu='+-noShortRoutes'
        busesalu='+-scanBuses -retainBusCopies'
        cyclesalu='+-noTransitions'
    }
    $names=@($variants.Keys)
    foreach($i in $StartAt..$Count) {
        foreach ($j in 0..($names.Count-1)) {
            $variant=$names[($j+$i-1)%$names.Count]
            & $run "$Prefix-Mix-$variant-$i" warmalu $variants[$variant]
        }
    }
} elseif ($Suite -eq 'alu') {
    foreach ($i in 1..$Count) {
        $modes=if ($i%2) {'oldalu','alu'} else {'alu','oldalu'}
        foreach($case in 'Mix','Short','Held') {
            foreach ($mode in $modes) { & $run "$Prefix-$case-$mode-$i" $mode }
        }
    }
} else {throw 'Unknown series'}
