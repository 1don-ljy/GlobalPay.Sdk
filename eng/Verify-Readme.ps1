[CmdletBinding()]
param(
    [string]$PackageSource,
    [string]$TestPackageVersion
)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
if ([bool]$PackageSource -ne [bool]$TestPackageVersion) { throw "Supply both the package source and version." }
$root = Split-Path -Parent $PSScriptRoot
$path = Join-Path $root "artifacts/readme"
$sample = Join-Path $root "samples/MomoQuickstart"

function Get-ExampleCode([string]$text) {
    # Comments may be translated, but the code copied by consumers must stay in sync.
    ($text -replace '(?m)^\s*//[^\r\n]*\r?\n', '' -replace '\r\n', "`n").Trim()
}

function Test-MomoCheckout([string]$file, [string]$code) {
    $mode = if ($PackageSource) { "package" } else { "project" }
    $dir = Join-Path $path "$mode/$file"
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $reference = if ($PackageSource) {
        "<PackageReference Include=`"GlobalPay.Providers.Momo`" VersionOverride=`"[$TestPackageVersion]`" />"
    } else {
        '<ProjectReference Include="../../../../src/GlobalPay.Providers.Momo/GlobalPay.Providers.Momo.csproj" />'
    }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>$reference</ItemGroup>
</Project>
"@ | Set-Content -LiteralPath "$dir/Quickstart.csproj" -Encoding utf8
    Set-Content -LiteralPath "$dir/Checkout.cs" -Value $code -Encoding utf8
    Copy-Item -LiteralPath "$sample/Program.cs" -Destination $dir -Force
    $flags = @()
    if ($PackageSource) { $flags += "-p:RestoreAdditionalProjectSources=$PackageSource" }
    dotnet build "$dir/Quickstart.csproj" -c Release @flags
    if ($LASTEXITCODE) { throw "MoMo-only compilation failed for $file" }
    if ($PackageSource) {
        $assets = Get-Content -LiteralPath "$dir/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
        $packages = @($assets.targets['net8.0'].Keys | Where-Object { $_ -like 'GlobalPay.*' })
        $expected = @("GlobalPay.Core/$TestPackageVersion", "GlobalPay.Providers.Momo/$TestPackageVersion")
        if (Compare-Object $expected $packages) { throw "Unexpected SDK dependencies in $file" }
    }

    $attempt = Join-Path $dir "$([guid]::NewGuid().ToString('N')).json"
    foreach ($expected in "CREATE RequiresAction", "QUERY Succeeded") {
        $result = dotnet "$dir/bin/Release/net8.0/Quickstart.dll" $attempt
        if ($LASTEXITCODE -or $result -cne "$expected $attempt") { throw "Expected $expected from $file, received $result" }
    }
    Write-Output "PASS $file MoMo-only $mode, create and query in separate processes"
}

if (!$PackageSource) {
    dotnet build "$sample/MomoQuickstart.csproj" -c Release
    if ($LASTEXITCODE) { throw "Standalone MoMo sample compilation failed." }
}

$exampleCount = $null
foreach ($file in "README.md", "README.zh-CN.md") {
    $readme = Get-Content -LiteralPath "$root/$file" -Raw -Encoding utf8
    $snippets = @([regex]::Matches($readme, '(?ms)^```csharp[ \t]*\r?\n(.*?)^```[ \t]*\r?$') |
        ForEach-Object { $_.Groups[1].Value.TrimEnd() })
    if ($snippets.Count -lt 5) { throw "Missing C# examples in $file" }
    if ($null -ne $exampleCount -and $snippets.Count -ne $exampleCount) {
        throw "The English and Chinese README files have different C# example counts."
    }
    $exampleCount = $snippets.Count
    $single = @($snippets | Where-Object { $_ -match 'SingleMomo\(|public sealed record SavedPayment\(' })
    $other = $snippets | Where-Object { $_ -notin $single }
    $quickstart = $single -join "`n`n"
    if ($single.Count -ne 2 -or (Get-ExampleCode $quickstart) -cne (Get-ExampleCode (Get-Content "$sample/Checkout.cs" -Raw))) {
        throw "Update the MoMo example and SavedPayment in $file and samples/MomoQuickstart/Checkout.cs together."
    }
    Test-MomoCheckout $file $quickstart
    if ($PackageSource) { continue }

    $full = Join-Path $path "full/$file"
    New-Item -ItemType Directory -Path $full -Force | Out-Null
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../../../src/*/*.csproj" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath "$full/Examples.csproj" -Encoding utf8
    Set-Content -LiteralPath "$full/Checkout.cs" -Value $quickstart -Encoding utf8
    Set-Content -LiteralPath "$full/Examples.cs" -Value ($other -join "`n`n") -Encoding utf8
    dotnet build "$full/Examples.csproj" -c Release
    if ($LASTEXITCODE) { throw "Example compilation failed for $file" }
    Write-Output "PASS compiled $exampleCount examples from $file"
}
