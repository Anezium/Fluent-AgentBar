$ErrorActionPreference = "Stop"

$projectPath = "winui\FluentAgentBar.csproj"
$framework = "net8.0-windows10.0.19041.0"
$runtime = "win-x64"
$configuration = "Release"
$platform = "x64"

[xml]$project = Get-Content $projectPath
$version = $project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not read Version from $projectPath"
}

$repoRoot = (Resolve-Path ".").Path
$releaseBin = Join-Path $repoRoot "winui\bin\$platform\$configuration\$framework\$runtime"
$artifactRoot = Join-Path $repoRoot "artifacts"
$artifactName = "FluentAgentBar-v$version-win-x64"
$artifactDir = Join-Path $artifactRoot $artifactName
$zipPath = "$artifactDir.zip"

function Assert-UnderRepo([string]$PathToCheck) {
    $resolvedTarget = [IO.Path]::GetFullPath($PathToCheck)
    $repoPrefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) +
        [IO.Path]::DirectorySeparatorChar
    if (!$resolvedTarget.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to write outside repo: $PathToCheck"
    }
}

Assert-UnderRepo $releaseBin
Assert-UnderRepo $artifactDir

if (Test-Path $releaseBin) {
    Remove-Item -LiteralPath $releaseBin -Recurse -Force
}

dotnet build $projectPath -c $configuration -p:Platform=$platform
if ($LASTEXITCODE -ne 0) {
    throw "WinUI release build failed with exit code $LASTEXITCODE"
}

if (Test-Path (Join-Path $releaseBin "FluentAgentBar.Tests")) {
    throw "Release output unexpectedly includes nested test build artifacts"
}

foreach ($requiredFile in @("FluentAgentBar.exe", "FluentAgentBar.dll", "WpfTaskbarWidget.dll", "FluentAgentBar.pri", "App.xbf")) {
    $path = Join-Path $releaseBin $requiredFile
    if (!(Test-Path $path)) {
        throw "Release output is missing required WinUI file: $requiredFile"
    }
}

if (Test-Path $artifactDir) {
    Remove-Item -LiteralPath $artifactDir -Recurse -Force
}

if (Test-Path $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

New-Item -ItemType Directory -Force $artifactRoot | Out-Null
Copy-Item -Path $releaseBin -Destination $artifactDir -Recurse
$launcherDir = Join-Path $artifactDir "T3Antigravity"
dotnet publish tools\T3Antigravity -c $configuration -r $runtime --self-contained false -o $launcherDir
if ($LASTEXITCODE -ne 0 -or !(Test-Path (Join-Path $launcherDir "agy.exe"))) {
    throw "T3 Antigravity launcher publish failed"
}
Compress-Archive -Path (Join-Path $artifactDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

Get-Item (Join-Path $artifactDir "FluentAgentBar.exe"), $zipPath |
    Select-Object FullName, Length
