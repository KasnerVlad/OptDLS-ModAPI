param(
    [string]$UnityData='D:\Unity\Versions\6000.3.22f1\Editor\Data',
    [string]$Managed='Builds\v1.3\OptDLS_Data\Managed',
    [switch]$Reuse
)
# Run in the repository root. Use -Reuse to re-test the same binaries.
$ErrorActionPreference='Stop'
$dest=Join-Path $PSScriptRoot 'V13-ABI'
$work=Join-Path $dest 'scratch'
New-Item -ItemType Directory -Path $work -Force | Out-Null
$oldMono=$env:MONO_PATH
try {
    # Use the editor's complete runtime. The stripped Player mscorlib omits
    # Console.WriteLine overloads needed only by this standalone test program.
    Copy-Item -Path "$Managed\DLS*.dll" -Destination $work
    $env:MONO_PATH=$work
    foreach($version in 'v1.2-pretests','v1.2'){
        $lib="Builds\$version\OptDLS_Data\Managed"
        $app=Join-Path $work "$version.exe"
        if(!$Reuse){
            & "$UnityData\NetCoreRuntime\dotnet.exe" "$UnityData\DotNetSdkRoslyn\csc.dll" -nologo -nostdlib -target:exe "-out:$app" "-reference:$UnityData\MonoBleedingEdge\lib\mono\4.5\mscorlib.dll" "-reference:$lib\DLS.dll" "-reference:$lib\DLS.Description.dll" Tests\LegacyPin.cs
            if($LASTEXITCODE -ne 0){throw "Cannot compile $version"}
        }
        $result=& "$UnityData\MonoBleedingEdge\bin\mono.exe" $app
        if($LASTEXITCODE -ne 0 -or $result -notmatch 'State=00ab00cb'){throw "ABI check failed for $version"}
        $result | Out-File -Encoding UTF8 "$dest\$version.txt"
        Get-FileHash -Algorithm SHA256 -LiteralPath $app,"$lib\DLS.dll","$work\DLS.dll" |
            Select-Object Path,Hash | Export-Csv -NoTypeInformation -Encoding UTF8 "$dest\$version.csv"
    }
}
finally { $env:MONO_PATH=$oldMono }
