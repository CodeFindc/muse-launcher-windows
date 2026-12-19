param(
    [string]$SingBoxVersion = "1.14.9",
    [string]$ExpectedSha256 = "51fe912f6b357aca1863a747e9e521603c922fdc1557eecbef5f1271186c76f1",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

# Optional manual installer for official sing-box.exe (windows-amd64) with SHA-256 verification.
# Defaults to %LocalAppData%\MuseLauncher so main release ZIP stays clean of unsigned Go binaries.
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $env:LOCALAPPDATA "MuseLauncher"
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
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        $ActualHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($ActualHash -ne $ExpectedSha256.Trim().ToLowerInvariant()) {
            throw "SHA-256 mismatch for $ZipName (expected $ExpectedSha256, got $ActualHash)"
        }
        Write-Host "==> SHA-256 verified: $ActualHash"
    }
    Expand-Archive -Path $ZipPath -DestinationPath $TempDir -Force
    $Exe = Get-ChildItem -Path $TempDir -Recurse -Filter "sing-box.exe" | Select-Object -First 1
    if (-not $Exe) { throw "sing-box.exe not found in archive" }
    $Dest = Join-Path $OutDir "sing-box.exe"
    Copy-Item -Path $Exe.FullName -Destination $Dest -Force
    Write-Host "==> Installed: $Dest"
} finally {
    Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
}
