<#
.SYNOPSIS
    GroupPanel 一键编译脚本（无需安装 Visual Studio，直接使用 Windows 自带 .NET Framework C# 编译器）。

.DESCRIPTION
    1. 自动定位系统自带的 Framework64 / Framework csc.exe。
    2. 确保 src 下的 C# 源码为 UTF-8 带 BOM（防止中文在非英文系统下编译乱码）。
    3. 将 LauncherStub.cs 作为名为 GroupPanel.LauncherStub.cs 的内嵌资源编译进主程序 GroupPanel.exe。
    4. 可选参数：
       -OutDir <目录>   指定输出目录（默认输出到脚本所在仓库根目录）。
       -SkipEntries     只编译主程序，不预编译示例入口 exe（主程序运行后也会自动按需生成入口）。
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\build.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -OutDir .\release-dist
#>
param(
    [string]$OutDir = "",
    [switch]$SkipEntries
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

# 1. 定位 C# 编译器
$cscCandidates = @(
    "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw "未找到系统自带 .NET Framework csc.exe（请确认已安装 .NET Framework 4.x）。" }
Write-Host "使用编译器: $csc" -ForegroundColor Cyan

# 2. 统一源码编码为 UTF-8 with BOM（C# 编译器对中文注释/字符串最稳妥的编码）
$srcDir = Join-Path $root 'src'
$csFiles = Get-ChildItem -LiteralPath $srcDir -Filter '*.cs'
foreach ($f in $csFiles) {
    $rawBytes = [System.IO.File]::ReadAllBytes($f.FullName)
    $hasBom = ($rawBytes.Length -ge 3 -and $rawBytes[0] -eq 0xEF -and $rawBytes[1] -eq 0xBB -and $rawBytes[2] -eq 0xBF)
    $text = [System.IO.File]::ReadAllText($f.FullName, [System.Text.Encoding]::UTF8)
    if (-not $hasBom) {
        [System.IO.File]::WriteAllText($f.FullName, $text, (New-Object System.Text.UTF8Encoding $true))
        Write-Host "已转换为 UTF-8 BOM: $($f.Name)" -ForegroundColor DarkGray
    }
}

# 3. 确定输出路径
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $outFull = $root
} else {
    $outFull = [System.IO.Path]::GetFullPath((Join-Path $root $OutDir))
}
New-Item -ItemType Directory -Path $outFull -Force | Out-Null
$outAssets = Join-Path $outFull 'assets'
New-Item -ItemType Directory -Path $outAssets -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'assets\main.ico') -Destination (Join-Path $outAssets 'main.ico') -Force
foreach ($extraIco in @('社交.ico', '论坛.ico')) {
    $p = Join-Path $root "assets\$extraIco"
    if (Test-Path $p) { Copy-Item -LiteralPath $p -Destination (Join-Path $outAssets $extraIco) -Force }
}

# 4. 查找 UIAutomation 程序集（供任务栏 UIA 元素识别）
$uia1 = Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\UIAutomationClient" -Recurse -Filter 'UIAutomationClient.dll' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
$uia2 = Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\UIAutomationTypes" -Recurse -Filter 'UIAutomationTypes.dll' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $uia1 -or -not $uia2) {
    # 回退到 Framework 目录下的 Reference Assemblies
    $uia1 = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\UIAutomationClient.dll"
    $uia2 = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\UIAutomationTypes.dll"
}

# 5. 编译主程序（内嵌 LauncherStub.cs 资源）
$mainOut = Join-Path $outFull 'GroupPanel.exe'
$iconMain = Join-Path $root 'assets\main.ico'
$stubSrc = Join-Path $srcDir 'LauncherStub.cs'
$mainArgs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/utf8output', '/optimize+',
    "/out:$mainOut", "/win32icon:$iconMain",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll', '/r:Accessibility.dll',
    "/r:$uia1", "/r:$uia2",
    "/resource:$stubSrc,GroupPanel.LauncherStub.cs",
    (Join-Path $srcDir 'GroupPanel.cs'),
    (Join-Path $srcDir 'PopupForm.cs'),
    (Join-Path $srcDir 'TabShellForm.cs'),
    (Join-Path $srcDir 'TaskbarWatcher.cs')
)
Write-Host "正在编译 GroupPanel.exe ..." -ForegroundColor Cyan
& $csc $mainArgs
if ($LASTEXITCODE -ne 0) { throw "主程序 GroupPanel.exe 编译失败（退出码 $LASTEXITCODE）" }

# 6. 生成干净的示例配置（仅当输出目录中不存在 groups.json 时写入 groups.example.json，绝不覆盖用户配置）
$exampleCfg = Join-Path $root 'groups.example.json'
if (Test-Path $exampleCfg) {
    Copy-Item -LiteralPath $exampleCfg -Destination (Join-Path $outFull 'groups.example.json') -Force
}

# 7. 预编译示例分组入口 exe（社交.exe / 论坛.exe），方便直接拖入任务栏固定
if (-not $SkipEntries) {
    $entryDir = Join-Path $outFull '分组入口'
    New-Item -ItemType Directory -Path $entryDir -Force | Out-Null
    foreach ($entryName in @('社交', '论坛')) {
        $ico = Join-Path $root "assets\$entryName.ico"
        if (-not (Test-Path $ico)) { $ico = $iconMain }
        $entryOut = Join-Path $entryDir ($entryName + '.exe')
        Write-Host "正在编译分组入口: $entryName.exe ..." -ForegroundColor Cyan
        & $csc /nologo /target:winexe /platform:anycpu /utf8output /optimize+ "/out:$entryOut" "/win32icon:$ico" /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll $stubSrc
        if ($LASTEXITCODE -ne 0) { throw "分组入口 $entryName.exe 编译失败" }
    }
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host " 编译成功！主程序: $mainOut" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
