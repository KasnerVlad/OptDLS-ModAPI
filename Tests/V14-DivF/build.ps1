param(
    [string[]]$Versions=@('original','v1','v1.1','v1.2','v1.3'),
    [string]$Unity='D:\Unity\Versions\6000.3.22f1\Editor\Unity.exe'
)
$ErrorActionPreference='Stop'
foreach($v in $Versions){
    if($v -notin 'original','v1','v1.1','v1.2','v1.3'){throw "Invalid version"}
    $src="$PSScriptRoot\scratch\$v"
    $cli='-batchmode -quit -projectPath "{0}" -executeMethod DivBuild.Run -logFile "{0}\build.log"' -f $src
    $p=Start-Process -FilePath $Unity -ArgumentList $cli -WindowStyle Hidden -PassThru
    $p.WaitForExit()
    if($p.ExitCode -ne 0){throw "Failed $v. See $src\build.log"}
}
