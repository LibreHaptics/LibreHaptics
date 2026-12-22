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
$AppCsproj = Join-Path $ScriptDir "src\LibreHaptics.Creator.App\LibreHaptics.Creator.App.csproj"
$ToolCsproj = Join-Path $ScriptDir "src\LibreHaptics.Creator.Tool\LibreHaptics.Creator.Tool.csproj"
$McpCsproj = Join-Path $ScriptDir "src\LibreHaptics.Creator.Mcp\LibreHaptics.Creator.Mcp.csproj"

function Read-CsprojVersion([string]$Path) {
    if (-not (Test-Path $Path)) { throw "Project not found: $Path" }
    [xml]$Xml = Get-Content -Path $Path -Raw -Encoding UTF8
    $Node = $Xml.SelectSingleNode("//Version")
    $Ver = if ($null -ne $Node) { $Node.InnerText.Trim() } else { "" }
    if ([string]::IsNullOrWhiteSpace($Ver)) { throw "Missing <Version> in $Path" }
    return $Ver
}

$AppVer = Read-CsprojVersion $AppCsproj
$ToolVer = Read-CsprojVersion $ToolCsproj
$McpVer = Read-CsprojVersion $McpCsproj
if (($AppVer -ne $ToolVer) -or ($AppVer -ne $McpVer)) {
    throw "Creator version mismatch (App='$AppVer', Tool='$ToolVer', Mcp='$McpVer')"
}
$Version = $AppVer

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $ScriptDir "dist"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$ResolvedOutDir = (Resolve-Path $OutputDir).Path

$WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) ("lh-creator-win-" + [System.Guid]::NewGuid().ToString("N"))
$PubApp = Join-Path $WorkDir "pub_app"
$PubTool = Join-Path $WorkDir "pub_tool"
$PubMcp = Join-Path $WorkDir "pub_mcp"
$PackageName = "LibreHapticsCreator-$Version-$Runtime"
$StageDir = Join-Path $WorkDir "stage"
$BundleDir = Join-Path $StageDir $PackageName
$ZipName = "$PackageName.zip"
$OutZip = Join-Path $ResolvedOutDir $ZipName
$OutSha = "$OutZip.sha256"

Write-Host "=== LibreHaptics Creator Windows Native Builder ==="
Write-Host "Version       : $Version"
Write-Host "Configuration : $Configuration"
Write-Host "Runtime       : $Runtime"
Write-Host "Output dir    : $ResolvedOutDir"
Write-Host ""

try {
    New-Item -ItemType Directory -Force -Path $PubApp, $PubTool, $PubMcp, $BundleDir | Out-Null

    foreach ($Item in @(
        @{ Proj = $AppCsproj; Out = $PubApp },
        @{ Proj = $ToolCsproj; Out = $PubTool },
        @{ Proj = $McpCsproj; Out = $PubMcp }
    )) {
        & dotnet publish $Item.Proj `
            -c $Configuration `
            -r $Runtime `
            --self-contained true `
            -p:DebugType=none `
            -p:DebugSymbols=false `
            -o $Item.Out

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for $($Item.Proj) with exit code $LASTEXITCODE"
        }
        Copy-Item -Path (Join-Path $Item.Out "*") -Destination $BundleDir -Recurse -Force
    }

    foreach ($Req in @(
        "LibreHaptics.Creator.App.exe",
        "lh-tool.exe",
        "lh-mcp.exe",
        "models\human_body.glb",
        "models\credit.txt"
    )) {
        $Full = Join-Path $BundleDir $Req
        if (-not (Test-Path $Full)) {
            throw "Required bundled file missing: $Full"
        }
    }

    foreach ($Doc in @("LICENSE", "NOTICE", "README.md", "README_MCP.md", "mcp-server.example.json")) {
        $Src = Join-Path $ScriptDir $Doc
        if (Test-Path $Src) {
            Copy-Item -Path $Src -Destination $BundleDir -Force
        }
    }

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

    Write-Host "Created Creator Windows zip: $OutZip"
    Write-Host "Created SHA-256            : $OutSha"
}
finally {
    if (Test-Path $WorkDir) {
        Remove-Item -Path $WorkDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
