param(
    [string]$SingBoxVersion = "1.14.9",
    [string]$OutDir = "",
    [string]$WorkDir = ""
)

$ErrorActionPreference = "Stop"

# Build slim in-process muse_box.dll (Go c-shared) from official sing-box source.
# Includes client proxy tags (QUIC + uTLS/REALITY + WireGuard + gVisor user-space netstack required by WireGuard without TUN); excludes Tailscale/ClashAPI/ACME.
$RootDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RootDir "src\MuseLauncher\bin\Release\net8.0-windows"
}
if ([string]::IsNullOrWhiteSpace($WorkDir)) {
    $WorkDir = Join-Path $RootDir ".build-musebox"
}

# Locate MinGW-w64 gcc if not already in PATH
if (-not (Get-Command gcc -ErrorAction SilentlyContinue)) {
    $gccDirs = @(
        "C:\msys64\mingw64\bin",
        "C:\msys64\ucrt64\bin",
        "C:\ProgramData\mingw64\mingw64\bin",
        "C:\Strawberry\c\bin"
    )
    foreach ($d in $gccDirs) {
        if (Test-Path (Join-Path $d "gcc.exe")) {
            $env:PATH = "$d;$env:PATH"
            break
        }
    }
}
if (-not (Get-Command gcc -ErrorAction SilentlyContinue)) {
    throw "MinGW-w64 gcc.exe not found in PATH. Install MSYS2 mingw-w64-x86_64-gcc to compile muse_box.dll."
}
if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
    throw "go.exe not found in PATH. Install Go 1.26+ to compile muse_box.dll."
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
# 解析为绝对路径，避免 Push-Location 到 $SrcRepo 后相对 -OutDir 落到子目录内
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$WorkDir = (Resolve-Path -LiteralPath $WorkDir).Path

$SrcRepo = Join-Path $WorkDir "sing-box"
$Tag = "v$SingBoxVersion"
if (-not (Test-Path (Join-Path $SrcRepo ".git"))) {
    Write-Host "==> Cloning SagerNet/sing-box $Tag ..."
    git clone --depth 1 --branch $Tag https://github.com/SagerNet/sing-box.git $SrcRepo
    if ($LASTEXITCODE -ne 0) { throw "git clone sing-box failed" }
} else {
    Write-Host "==> Updating cached SagerNet/sing-box to $Tag ..."
    git -C $SrcRepo fetch --depth 1 origin "refs/tags/${Tag}:refs/tags/${Tag}" --force
    if ($LASTEXITCODE -ne 0) { throw "git fetch sing-box $Tag failed" }
    git -C $SrcRepo checkout --force $Tag
    if ($LASTEXITCODE -ne 0) { throw "git checkout sing-box $Tag failed" }
}

$CmdDir = Join-Path $SrcRepo "cmd\musebox"
New-Item -ItemType Directory -Force -Path $CmdDir | Out-Null
Get-ChildItem -Path $CmdDir -Filter "*.go" -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item -Path (Join-Path $RootDir "native\musebox\*.go") -Destination $CmdDir -Force

$Tags = "with_quic,with_utls,with_wireguard,with_gvisor,badlinkname,tfogo_checklinkname0"
$LdFlags = "-X github.com/sagernet/sing-box/constant.Version=$SingBoxVersion -X runtime.godebugDefault=multipathtcp=0,tlssha1=1 -checklinkname=0 -s -w -buildid="
$DestDll = Join-Path $OutDir "muse_box.dll"
$DestHeader = Join-Path $OutDir "muse_box.h"

Push-Location $SrcRepo
try {
    $env:CGO_ENABLED = "1"
    $env:GOOS = "windows"
    $env:GOARCH = "amd64"
    $env:CGO_LDFLAGS = "-static-libgcc"
    $env:GOTOOLCHAIN = "local"

    Write-Host "==> Running Go unit tests for native/musebox ..."
    go test -v -tags $Tags -ldflags $LdFlags ./cmd/musebox
    if ($LASTEXITCODE -ne 0) { throw "go test native/musebox failed" }

    Write-Host "==> Building slim in-process muse_box.dll (sing-box $SingBoxVersion, tags=$Tags) ..."
    go build -v -trimpath -buildvcs=false -buildmode=c-shared -tags $Tags -ldflags $LdFlags -o $DestDll ./cmd/musebox
    if ($LASTEXITCODE -ne 0) { throw "go build muse_box.dll failed" }
    if (Test-Path $DestHeader) { Remove-Item -Force $DestHeader }

    # Verify muse_box.dll does not depend on external MinGW runtime DLLs (e.g. libgcc_s_seh-1.dll / libwinpthread-1.dll)
    if (Get-Command objdump -ErrorAction SilentlyContinue) {
        $imports = (& objdump -p $DestDll | Select-String "DLL Name:" | ForEach-Object { $_.Line.Trim() })
        Write-Host "==> muse_box.dll imports:"
        $imports | ForEach-Object { Write-Host "    $_" }
        $bad = $imports | Where-Object { $_ -match "libgcc|libwinpthread|libstdc" }
        if ($bad) {
            throw "muse_box.dll has unwanted MinGW runtime dependency: $($bad -join ', ')"
        }
    }

    $fi = Get-Item $DestDll
    Write-Host ("==> Built {0} ({1:N2} MB)" -f $fi.FullName, ($fi.Length / 1MB))
} finally {
    Pop-Location
}
