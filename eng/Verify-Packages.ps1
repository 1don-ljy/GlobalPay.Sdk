# Run from a Windows checkout with the .NET SDK and .NET Framework runtime.
param([string]$Baseline = "6fd5c4f")
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$run = [Guid]::NewGuid().ToString("N")
$work = Join-Path $root "artifacts/packages/$run"
$feed = Join-Path $work "feed"
$tools = Join-Path $root "artifacts/verify/tools"
$consumer = Join-Path $root "tests/GlobalPay.PackageConsumer"
$previous = "1.0.0-baseline.$run"
$current = "1.0.0-candidate.$run"
New-Item -ItemType Directory -Path $feed -Force | Out-Null

function Build-Consumer([string]$folder, [string]$version, [bool]$modern) {
    $path = Join-Path $work $folder
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    Copy-Item -LiteralPath "$consumer/GlobalPay.PackageConsumer.csproj","$consumer/Program.cs" -Destination $path
    dotnet build "$path/GlobalPay.PackageConsumer.csproj" -c Release "-p:RestoreAdditionalProjectSources=$feed" `
        "-p:TestPackageVersion=$version" "-p:TestModernContract=$modern"
}

function Test-Consumer([string]$folder) {
    $bin = Join-Path $work "$folder/bin/Release"
    & "$bin/net462/GlobalPay.PackageConsumer.exe"
    if ($LASTEXITCODE) { throw "Framework consumer failed" }
    dotnet "$bin/net8.0/GlobalPay.PackageConsumer.dll"
}

git -C $root archive --format=zip "-o" "$work/previous.zip" $Baseline -- src Directory.Build.props Directory.Packages.props
Expand-Archive -LiteralPath "$work/previous.zip" -DestinationPath "$work/previous"
$projects = Get-ChildItem "$root/src/*/*.csproj"
if ($projects.Count -ne 5) { throw "Expected five SDK packages" }
foreach ($project in $projects) {
    $id = $project.BaseName
    dotnet pack "$work/previous/src/$id/$id.csproj" -c Release "-p:PackageVersion=$previous" -o $feed
}
dotnet pack "$root/GlobalPay.sln" -c Release "-p:PackageVersion=$current" -o $feed
if (!(Test-Path "$tools/apicompat.exe")) {
    dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 11.0.101 --tool-path $tools
}
foreach ($project in $projects) {
    $id = $project.BaseName
    & "$tools/apicompat.exe" package "$feed/$id.$current.nupkg" --baseline-package "$feed/$id.$previous.nupkg"
    if ($LASTEXITCODE) { throw "API compatibility failed for $id" }
}

Build-Consumer "legacy" $previous $false
Test-Consumer "legacy"
Build-Consumer "current" $current $true
Test-Consumer "current"
# Run the unmodified pre-upgrade executable against the new assemblies without recompiling it.
foreach ($tfm in "net462","net8.0") {
    foreach ($project in $projects) {
        $dll = $project.BaseName + ".dll"
        Copy-Item -LiteralPath "$work/current/bin/Release/$tfm/$dll" -Destination "$work/legacy/bin/Release/$tfm/$dll" -Force
    }
}
Test-Consumer "legacy"
Write-Output "PASS package and API compatibility against $Baseline in $work"
