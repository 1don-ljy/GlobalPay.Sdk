$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$path = Join-Path $root "artifacts/readme"
New-Item -ItemType Directory -Path $path -Force | Out-Null
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../src/*/*.csproj" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath "$path/Examples.csproj" -Encoding utf8

$exampleCount = $null
foreach ($file in "README.md", "README.zh-CN.md") {
    $readme = Get-Content -LiteralPath "$root/$file" -Raw -Encoding utf8
    $snippets = [regex]::Matches($readme, '(?ms)^```csharp[ \t]*\r?\n(.*?)^```[ \t]*\r?$')
    if ($snippets.Count -lt 5) { throw "Missing C# examples in $file" }
    if ($null -ne $exampleCount -and $snippets.Count -ne $exampleCount) {
        throw "The English and Chinese README files have different C# example counts."
    }
    $exampleCount = $snippets.Count
    $code = ($snippets | ForEach-Object { $_.Groups[1].Value }) -join [Environment]::NewLine
    Set-Content -LiteralPath "$path/Examples.cs" -Value $code -Encoding utf8
    dotnet build "$path/Examples.csproj" -c Release
    if ($LASTEXITCODE) { throw "Example compilation failed for $file" }
    Write-Output "PASS compiled $exampleCount examples from $file"
}
