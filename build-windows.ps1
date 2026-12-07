[CmdletBinding()]
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",

    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectPath = Join-Path $ScriptDir "src\LibreHaptics.Player.Desktop\LibreHaptics.Player.Desktop.csproj"

if (-not (Test-Path $ProjectPath)) {
    throw "Desktop project not found: $ProjectPath"
}

[xml]$CsprojXml = Get-Content -Path $ProjectPath -Raw -Encoding UTF8
$VersionNode = $CsprojXml.SelectSingleNode("//Version")
$Version = if ($null -ne $VersionNode) { $VersionNode.InnerText.Trim() } else { "" }
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Missing <Version> in $ProjectPath"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $ScriptDir "dist"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$ResolvedOutDir = (Resolve-Path $OutputDir).Path

$WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ("lh-win-build-" + [System.Guid]::NewGuid().ToString("N"))
$PublishDir = Join-Path $WorkDir "publish"
$PackageName = "LibreHaptics-$Version-$Runtime"
$StageDir = Join-Path $WorkDir "stage"
$BundleDir = Join-Path $StageDir $PackageName
$ZipName = "$PackageName.zip"
$OutZip = Join-Path $ResolvedOutDir $ZipName
$OutSha = "$OutZip.sha256"

Write-Host "=== LibreHaptics Player Windows Native Builder ==="
Write-Host "Version       : $Version"
Write-Host "Configuration : $Configuration"
Write-Host "Runtime       : $Runtime"
Write-Host "Output dir    : $ResolvedOutDir"
Write-Host ""

try {
    New-Item -ItemType Directory -Force -Path $PublishDir, $BundleDir | Out-Null

    & dotnet publish $ProjectPath `
        -c $Configuration `
        -f net8.0-windows10.0.19041.0 `
        -r $Runtime `
        --self-contained true `
        -p:ProduceReferenceAssembly=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $PublishDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    $ExePath = Join-Path $PublishDir "LibreHaptics.exe"
    if (-not (Test-Path $ExePath)) {
        throw "Published Windows executable missing: $ExePath"
    }

    Copy-Item -Path (Join-Path $PublishDir "*") -Destination $BundleDir -Recurse -Force
    Copy-Item -Path (Join-Path $ScriptDir "README.md") -Destination $BundleDir -Force
    Copy-Item -Path (Join-Path $ScriptDir "LICENSE-MIT") -Destination $BundleDir -Force
    Copy-Item -Path (Join-Path $ScriptDir "LICENSE-APACHE") -Destination $BundleDir -Force

    if (Test-Path $OutZip) { Remove-Item -Force $OutZip }
    if (Test-Path $OutSha) { Remove-Item -Force $OutSha }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $StageDir,
        $OutZip,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )

    $Hash = (Get-FileHash -Path $OutZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $ShaContent = "$Hash  $ZipName`n"
    [System.IO.File]::WriteAllText($OutSha, $ShaContent, [System.Text.UTF8Encoding]::new($false))

    Write-Host "Created Windows zip: $OutZip"
    Write-Host "Created SHA-256    : $OutSha"
}
finally {
    if (Test-Path $WorkDir) {
        Remove-Item -Path $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
