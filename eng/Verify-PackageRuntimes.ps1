[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageSource,
    [string]$OutputDirectory = "artifacts/package-runtimes"
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$feed = (Resolve-Path -LiteralPath $PackageSource).Path
$project = Join-Path $PSScriptRoot '../tests/GlobalPay.PackageSmokeTest/GlobalPay.PackageSmokeTest.csproj'
$assets = Join-Path (Split-Path -Parent $project) 'obj/project.assets.json'
$packages = @(Get-ChildItem -LiteralPath $feed -File -Filter '*.nupkg')
$core = @($packages | Where-Object Name -Like 'GlobalPay.Core.*.nupkg')
if ($packages.Count -ne 5 -or $core.Count -ne 1 -or
    $core[0].Name -notmatch '^GlobalPay\.Core\.(\d+\.\d+\.\d+[-.A-Za-z0-9]*)\.nupkg$') {
    throw 'Supply the five packages exported by Verify-Packages.ps1.'
}
$version = $Matches[1]
$ids = 'GlobalPay.Core','GlobalPay.Extensions.DependencyInjection','GlobalPay.Providers.Airwallex',
    'GlobalPay.Providers.Momo','GlobalPay.Providers.ZaloPay'
foreach ($id in $ids) {
    if ($packages.Name -cnotcontains "$id.$version.nupkg") { throw "Missing $id at $version" }
}

function Test-Runtime([string]$framework, [string]$library, [string]$mode) {
    $output = Join-Path $OutputDirectory "$framework-$mode"
    $selfContained = if ($mode -eq 'FrameworkDependent') { 'false' } else { 'true' }
    dotnet publish $project -c Release -r win-x64 -f $framework --self-contained $selfContained `
        "-p:RestoreAdditionalProjectSources=$feed" "-p:TestPackageVersion=$version" `
        -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low "-p:SmokePublishMode=$mode" -o $output
    if ($LASTEXITCODE) { throw "Publish failed for $framework $mode" }
    $resolved = (Get-Content -LiteralPath $assets -Raw | ConvertFrom-Json -AsHashtable).targets["$framework/win-x64"]
    foreach ($id in $ids) {
        $item = $resolved["$id/$version"]
        $dll = "lib/$library/$id.dll"
        if ($item.type -ne 'package' -or $item.compile.Keys -cnotcontains $dll -or $item.runtime.Keys -cnotcontains $dll) {
            throw "Expected $framework to compile and run $dll from $version"
        }
    }
    & (Join-Path $output 'GlobalPay.PackageSmokeTest.exe')
    if ($LASTEXITCODE) { throw "Runtime checks failed for $framework $mode" }
    Write-Output "PASS $framework $mode uses five $library packages at $version"
}

# A self-contained .NET 6 test cannot silently roll forward to an installed runtime.
Test-Runtime net6.0 netstandard2.0 SelfContained
Test-Runtime net10.0 net8.0 FrameworkDependent
Test-Runtime net10.0 net8.0 NativeAot
