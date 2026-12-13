param(
    [string]$SingBoxVersion = "1.14.9",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

# Download official full-featured sing-box.exe (windows-amd64) next to MuseLauncher output
$RootDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RootDir "src\MuseLauncher\bin\Release\net8.0-windows"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$ZipName = "sing-box-$SingBoxVersion-windows-amd64.zip"
$Url = "https://github.com/SagerNet/sing-box/releases/download/v$SingBoxVersion/$ZipName"
$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("muse_sb_" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

try {
    $ZipPath = Join-Path $TempDir $ZipName
    Write-Host "==> Downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $ZipPath
    Expand-Archive -Path $ZipPath -DestinationPath $TempDir -Force
    $Exe = Get-ChildItem -Path $TempDir -Recurse -Filter "sing-box.exe" | Select-Object -First 1
    if (-not $Exe) { throw "sing-box.exe not found in archive" }
    $Dest = Join-Path $OutDir "sing-box.exe"
    Copy-Item -Path $Exe.FullName -Destination $Dest -Force
    Write-Host "==> Bundled: $Dest"
} finally {
    Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
}
