#requires -Version 7.3
# Compare archived sources without checking out another branch or modifying the SDK.
[CmdletBinding()]
param(
    [ValidateRange(1, 10000)][int]$DurationMs = 600,
    [ValidateRange(1, 10000)][int]$WarmupMs = 150
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    $out = "artifacts/locks-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $out | Out-Null
    Write-Output "Output directory: $out"
    $versions = [ordered]@{ base = '8117653'; merchant = '7678d8f'; striped = '8117653'; current = '4c846d8' }
    $file = 'src/GlobalPay.Core/Merchants/VersionedProviderCache.cs'
    foreach ($label in $versions.Keys) {
        $commit = git rev-parse --verify "$($versions[$label])^{commit}"
        git -c core.autocrlf=false archive --format=zip -o "$out/$label.zip" $commit -- src Directory.Build.props Directory.Packages.props
        Expand-Archive -LiteralPath "$out/$label.zip" -DestinationPath "$out/$label"
        if ($label -eq 'striped') {
            $patch = Get-Content -LiteralPath "$PSScriptRoot/striped-8117653.diff" -Raw
            [IO.File]::WriteAllText("$PWD/$out/striped.diff", $patch.ReplaceLineEndings("`n"))
            if ((git hash-object --no-filters "$out/$label/$file") -ne '0f1dce34a30fc82e6fe59a51a70824bc0a6528c2') {
                throw 'Unexpected baseline source'
            }
            git -c core.autocrlf=false apply --unidiff-zero --directory="$out/$label" "$out/striped.diff"
            if ((git hash-object --no-filters "$out/$label/$file") -ne 'e02ab5ca34884aa51a23ea41ba6b8e251bdd52c9') {
                throw 'Striped source differs from 6f7c3c4'
            }
        }
        $source = (Resolve-Path "$out/$label").Path
        dotnet build docs/benchmarks/LockBench.csproj -c Release --no-incremental "-p:GlobalPaySourceRoot=$source" -o "$out/apps/$label"
    }

    $orders = 'base merchant current striped', 'merchant striped base current', 'striped current merchant base', 'current base striped merchant'
    for ($round = 0; $round -lt $orders.Count; $round++) {
        foreach ($label in ($orders[$round] -split ' ')) {
            Write-Output "Round $round, $label"
            dotnet "$out/apps/$label/LockBench.dll" $label $round $DurationMs $WarmupMs "$out/$round-$label.csv"
        }
    }
    $rows = @(Get-ChildItem -Path "$out/[0-3]-*.csv" | ForEach-Object { Import-Csv -LiteralPath $_.FullName })
    if ($rows.Count -ne 240) { throw 'Expected four rounds of fifteen rows for each SDK' }
    $rows | Export-Csv -LiteralPath "$out/all.csv" -NoTypeInformation -UseQuotes AsNeeded
    Write-Output "Results: $out/all.csv"
}
finally {
    Pop-Location
}
