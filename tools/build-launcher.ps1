$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { throw "找不到 Windows 自带 C# 编译器 csc.exe" }
foreach ($assembly in @("Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll", "WebView2Loader.dll")) {
    if (-not (Test-Path (Join-Path $root $assembly))) { throw "缺少 WebView2 依赖: $assembly" }
}
$arguments = @(
    "/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/codepage:65001",
    "/win32icon:$root\build\icon.ico", "/win32manifest:$root\launcher\app.manifest",
    "/out:$root\FrameGIF.exe",
    "/reference:System.Windows.Forms.dll", "/reference:System.Drawing.dll",
    "/reference:System.Web.Extensions.dll",
    "/reference:$root\Microsoft.Web.WebView2.Core.dll",
    "/reference:$root\Microsoft.Web.WebView2.WinForms.dll",
    "$root\launcher\Launcher.cs",
    "$root\launcher\Backend.cs"
)
& $csc $arguments
if ($LASTEXITCODE -ne 0) { throw "FrameGIF.exe 编译失败，退出码 $LASTEXITCODE" }
Write-Host "已生成 $root\FrameGIF.exe"