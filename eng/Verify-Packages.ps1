# Run on Windows with full Git history and both the .NET SDK and .NET Framework runtime.
param(
    [string]$Baseline = "6fd5c4f",
    [string]$V1Baseline = "b209635",
    [string]$V2Baseline = "5ad9591f8a28b598998520136145f2fb5f657590",
    [string]$OutputDirectory
)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$run = [Guid]::NewGuid().ToString("N")
$work = Join-Path $root "artifacts/packages/$run"
$feed = Join-Path $work "feed"
$tools = Join-Path $root "artifacts/verify/tools"
$projects = Get-ChildItem "$root/src/*/*.csproj"
if ($projects.Count -ne 5) { throw "Expected five SDK packages" }
$legacy = "1.0.0-legacy.$run"
$v1 = "1.0.0-stable.$run"
$v2 = "2.0.0-baseline.$run"
$head = git -C $root rev-parse HEAD
$prefix = ([xml](Get-Content -Raw -LiteralPath "$root/src/Directory.Build.props")).Project.PropertyGroup.VersionPrefix
if ($prefix -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid SDK version prefix" }
if ($env:GITHUB_ACTIONS -eq 'true') {
    if ($env:GITHUB_RUN_ID -notmatch '^[1-9]\d*$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$') {
        throw "Expected a GitHub run ID and attempt number"
    }
    $current = "$prefix-preview.$env:GITHUB_RUN_ID.$env:GITHUB_RUN_ATTEMPT"
} else {
    $current = "$prefix-preview.local.$run"
}
if ($OutputDirectory) {
    $OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    if ((Test-Path -LiteralPath $OutputDirectory) -and (Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.nupkg')) {
        throw "Use a fresh output directory to avoid mixing packages or overwriting a previous candidate."
    }
}
Write-Output "Checking GlobalPay $current from $head"
New-Item -ItemType Directory -Path $feed -Force | Out-Null

function Build-PackageSnapshot([string]$name, [string]$commit, [string]$version) {
    $paths = @("src", "Directory.Build.props", "Directory.Packages.props")
    if ($name -ne "legacy") { $paths += "tests/GlobalPay.PackageConsumer" }
    git -C $root archive --format=zip -o "$work/$name.zip" $commit -- @paths
    Expand-Archive -LiteralPath "$work/$name.zip" -DestinationPath "$work/$name"
    foreach ($project in $projects) {
        $id = $project.BaseName
        dotnet pack "$work/$name/src/$id/$id.csproj" -c Release "-p:PackageVersion=$version" -o $feed
    }
}

function Test-PackageContents([string]$id, [string]$version) {
    $archive = [System.IO.Compression.ZipFile]::OpenRead("$feed/$id.$version.nupkg")
    try {
        foreach ($tfm in "net462", "netstandard2.0", "net8.0") {
            if (!$archive.GetEntry("lib/$tfm/$id.dll")) { throw "Missing $tfm in $id" }
        }
        if (!$archive.GetEntry("PACKAGE.md")) { throw "Missing package README in $id" }
        $reader = [System.IO.StreamReader]::new($archive.GetEntry("$id.nuspec").Open())
        try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
        if ($metadata.id -cne $id -or $metadata.version -cne $version -or $metadata.repository.commit -cne $head) {
            throw "Unexpected package identity, version or Git commit for $id"
        }
        if (@($metadata.dependencies.group).Count -ne 3) { throw "Missing dependency groups in $id" }
        foreach ($group in $metadata.dependencies.group) {
            $sdk = @($group.dependency | Where-Object { $_.id -like 'GlobalPay.*' })
            if ($id -eq 'GlobalPay.Core') {
                if ($sdk.Count) { throw "Unexpected SDK dependency in Core" }
            } elseif ($sdk.Count -ne 1 -or $sdk[0].id -cne 'GlobalPay.Core' -or $sdk[0].version -cne $version) {
                throw "Expected $id to depend on GlobalPay.Core $version"
            }
        }
    } finally { $archive.Dispose() }
}

function Test-PaymentLookupSurface {
    $paths = foreach ($project in $projects) { "$feed/$($project.BaseName).$current.nupkg" }
    $api = & "$PSScriptRoot/Get-PublicApi.ps1" -Package $paths
    $api | Export-Csv -LiteralPath "$work/public-api.csv" -NoTypeInformation
    # The 2.0 baseline predates both lookup extensions and cannot catch a reintroduced alias.
    $parameters = '(GlobalPay.IPaymentGateway,GlobalPay.PaymentBinding,GlobalPay.QueryPaymentRequest,System.Threading.CancellationToken)'
    $expected = "M:GlobalPay.PaymentLookupExtensions.FindPaymentAsync$parameters"
    foreach ($tfm in 'net462', 'netstandard2.0', 'net8.0') {
        $matchesForTarget = @($api | Where-Object {
            $_.Framework -eq $tfm -and $_.Extension -and $_.Id.EndsWith($parameters, [StringComparison]::Ordinal) -and
            $_.Returns -cmatch '^System\.Threading\.Tasks\.Task<GlobalPay\.PaymentResult\??>$'
        })
        if ($matchesForTarget.Count -ne 1 -or $matchesForTarget[0].Package -cne 'GlobalPay.Core' -or
            $matchesForTarget[0].Id -cne $expected) {
            throw "Unexpected payment lookup extensions for $tfm. Review $work/public-api.csv"
        }
    }
    Write-Output 'PASS one bound payment lookup extension across all SDK packages on each target'
}

function Test-MajorChanges {
    # Every reviewed diagnostic must occur exactly once in Core for each target. No wildcard suppressions.
    $expected = foreach ($tfm in "net462", "netstandard2.0", "net8.0") {
        foreach ($entry in Get-Content -LiteralPath "$PSScriptRoot/ApiChanges-2.0.txt") {
            "lib/$tfm/GlobalPay.Core.dll $entry"
        }
    }
    $report = "$work/v1-to-v2.xml"
    & "$tools/apicompat.exe" package "$feed/GlobalPay.Core.$current.nupkg" `
        --baseline-package "$feed/GlobalPay.Core.$v1.nupkg" --generate-suppression-file --suppression-output-file $report
    $actual = foreach ($issue in ([xml](Get-Content -LiteralPath $report -Raw)).Suppressions.Suppression) {
        if ($issue.IsBaselineSuppression -ne "true" -or $issue.Left -cne $issue.Right) {
            throw "Unexpected diagnostic in $report"
        }
        "$($issue.Left) $($issue.DiagnosticId) $($issue.Target)"
    }
    $difference = Compare-Object $expected $actual -CaseSensitive
    if ($difference) {
        $difference | Format-List | Out-String | Write-Output
        throw "Review every added or removed 1.x to 2.0 diagnostic before updating the manifest."
    }
    Write-Output "PASS $($actual.Count) reviewed Core diagnostics across three targets"
}

function Build-Consumer([string]$folder, [string]$source, [string]$version, [bool]$modern = $true) {
    $path = Join-Path $work $folder
    $consumer = Join-Path $source "tests/GlobalPay.PackageConsumer"
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    Copy-Item -LiteralPath "$consumer/GlobalPay.PackageConsumer.csproj","$consumer/Program.cs" -Destination $path
    dotnet build "$path/GlobalPay.PackageConsumer.csproj" -c Release "-p:RestoreAdditionalProjectSources=$feed" `
        "-p:TestPackageVersion=$version" "-p:TestModernContract=$modern"
    Test-Consumer $folder
}

function Test-Consumer([string]$folder) {
    $bin = Join-Path $work "$folder/bin/Release"
    Write-Output "Running $folder"
    & "$bin/net462/GlobalPay.PackageConsumer.exe"
    if ($LASTEXITCODE) { throw "Framework consumer failed" }
    dotnet "$bin/net8.0/GlobalPay.PackageConsumer.dll"
}

function Test-AssemblyReplacement([string]$old, [string]$new) {
    foreach ($tfm in "net462","net8.0") {
        foreach ($project in $projects) {
            $dll = $project.BaseName + ".dll"
            Copy-Item -LiteralPath "$work/$new/bin/Release/$tfm/$dll" -Destination "$work/$old/bin/Release/$tfm/$dll" -Force
        }
    }
    Test-Consumer $old
    Write-Output "PASS $old binary running with $new assemblies"
}

Build-PackageSnapshot "legacy" $Baseline $legacy
Build-PackageSnapshot "v1" $V1Baseline $v1
Build-PackageSnapshot "v2" $V2Baseline $v2
dotnet pack "$root/GlobalPay.sln" -c Release "-p:Version=$current" -o $feed
if (!(Test-Path "$tools/apicompat.exe")) {
    dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 11.0.101 --tool-path $tools
}
foreach ($project in $projects) {
    $id = $project.BaseName
    Test-PackageContents $id $current
    & "$tools/apicompat.exe" package "$feed/$id.$v1.nupkg" --baseline-package "$feed/$id.$legacy.nupkg"
    & "$tools/apicompat.exe" package "$feed/$id.$current.nupkg" --baseline-package "$feed/$id.$v2.nupkg"
    if ($id -eq "GlobalPay.Core") {
        Test-MajorChanges
    } else {
        & "$tools/apicompat.exe" package "$feed/$id.$current.nupkg" --baseline-package "$feed/$id.$v1.nupkg"
    }
}

Test-PaymentLookupSurface

# Keep both historical consumers immutable. Only replace binaries within the same major.
Build-Consumer "app-legacy" "$work/v1" $legacy $false
Build-Consumer "app-v1" "$work/v1" $v1
Test-AssemblyReplacement "app-legacy" "app-v1"
Build-Consumer "app-v2" "$work/v2" $v2
Build-Consumer "app-current" $root $current
Test-AssemblyReplacement "app-v2" "app-current"
& "$PSScriptRoot/Verify-Readme.ps1" -PackageSource $feed -TestPackageVersion $current
if ($OutputDirectory) {
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    foreach ($project in $projects) {
        $file = "$($project.BaseName).$current.nupkg"
        [IO.File]::Copy("$feed/$file", (Join-Path $OutputDirectory $file), $false)
    }
    Write-Output "PASS exported five verified $current packages from $head to $OutputDirectory"
}
Write-Output "PASS 1.x ($Baseline to $V1Baseline), migration and 2.x ($V2Baseline to candidate) in $work"
