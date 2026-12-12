$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$path = Join-Path $root "artifacts/readme"
New-Item -ItemType Directory -Path $path -Force | Out-Null
$readme = Get-Content -LiteralPath "$root/README.md" -Raw -Encoding utf8
$snippets = [regex]::Matches($readme, '(?ms)^```csharp[ \t]*\r?\n(.*?)^```[ \t]*\r?$')
if ($snippets.Count -lt 4) { throw "Expected registration, payment, webhook and refund C# examples" }
$code = ($snippets | ForEach-Object { $_.Groups[1].Value }) -join [Environment]::NewLine
Set-Content -LiteralPath "$path/Examples.cs" -Value $code -Encoding utf8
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
dotnet build "$path/Examples.csproj" -c Release
if ($LASTEXITCODE) { throw "README compile failed" }
Write-Output "PASS compiled $($snippets.Count) README examples"
