# Windows 正式包构建。不自动执行 git 提交、推送或发布。
# 默认与 CI (.github/workflows/build.yml) 保持一致的 framework-dependent 输出，如需独立运行时请传 -SelfContained。
param(
    [switch]$RunWindowsSmoke,
    [switch]$SelfContained
)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    $version = "1.3.0"
    $outDir = "publish/release-win-x64"
    $zip = "publish/MuseLauncher-win-x64-v$version.zip"
    Write-Host "== Core + loopback 协议回归 ==" -ForegroundColor Cyan
    dotnet test tests/MuseLauncher.Core.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw "回归测试失败，停止打包" }
    Write-Host "== 编译 Windows WebView2 冒烟入口 ==" -ForegroundColor Cyan
    dotnet build tests/MuseLauncher.WindowsSmoke -c Release
    if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟入口编译失败" }
    if ($RunWindowsSmoke) {
        dotnet run --project tests/MuseLauncher.WindowsSmoke -c Release --no-build
        if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟测试失败，停止打包" }
    } else {
        Write-Warning "未运行 Windows WebView2 冒烟测试"
    }
    Write-Host "== 正式包 ==" -ForegroundColor Cyan
    $scArg = if ($SelfContained) { "true" } else { "false" }
    dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained $scArg -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "发布构建失败" }
    if ((Get-Command go -ErrorAction SilentlyContinue) -and ((Get-Command gcc -ErrorAction SilentlyContinue) -or (Test-Path "C:\msys64\mingw64\bin\gcc.exe"))) {
        Write-Host "== 编译精简进程内 muse_box.dll ==" -ForegroundColor Cyan
        & (Join-Path $PSScriptRoot "scripts\build-musebox.ps1") -OutDir $outDir
        if ($LASTEXITCODE -ne 0) { throw "muse_box.dll 编译失败" }
    } else {
        Write-Warning "本机未检测到 Go + MinGW-w64 gcc，跳过 muse_box.dll 编译（CI 会自动编译内置）"
    }
    if (Test-Path $zip) { throw "发布包已存在，请另存或确认后手动移除：$zip" }
    Compress-Archive -Path "$outDir/*" -DestinationPath $zip
    Write-Host "完成：$zip" -ForegroundColor Green
} finally {
    Pop-Location
}
