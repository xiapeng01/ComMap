<#
.SYNOPSIS
    ComMap 安装包冒烟测试：静默安装 -> 校验文件与注册表 -> 静默卸载 -> 校验清理干净。

.DESCRIPTION
    被 .github/workflows/build-installers.yml 的 "Smoke test installers" 步骤调用；
    失败原因会同时写进 check-run 注解（::error::）与运行摘要——
    Actions 的步骤日志对匿名访问不可见，只有注解能直接定位失败原因。

    本地可直接运行，所用逻辑与 CI 完全一致：
        powershell -File installer/smoke-test.ps1 -Version 0.1.9848.25078 -InstallerDir artifacts/installers

.PARAMETER Version
    安装包版本号，用于拼接安装包文件名。

.PARAMETER InstallerDir
    安装包所在目录。

.PARAMETER InstallTimeoutSeconds
    静默安装的最长等待时间，超时按失败处理并输出现场信息。

.PARAMETER UninstallTimeoutSeconds
    静默卸载的最长等待时间。
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$InstallerDir,
    [int]$InstallTimeoutSeconds = 300,
    [int]$UninstallTimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'

function Write-Diag {
    param([string]$Text)
    Write-Host $Text
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $Text
    }
}

function Fail-Step {
    param([string]$Message, [string]$Title = '安装包冒烟测试失败')
    # GitHub 注解里的换行必须编码成 %0A，否则只会显示第一行。
    $flat = ($Message -replace "`r`n", '%0A') -replace "`n", '%0A'
    Write-Host "::error title=$Title::$flat"
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $Message
    }
    throw $Message
}

# 等待进程退出；超时则杀掉进程并返回 $null，由调用方输出现场信息。
function Wait-ProcessExit {
    param($Process, [int]$TimeoutSeconds, [string]$Label)
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not $Process.HasExited -and $watch.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        Start-Sleep -Milliseconds 500
    }
    $watch.Stop()
    if (-not $Process.HasExited) {
        $window = '<无窗口>'
        try { if ($Process.MainWindowTitle) { $window = $Process.MainWindowTitle } } catch { $window = '<读取失败>' }
        Write-Diag "$Label 超过 $TimeoutSeconds 秒仍未退出（主窗口标题：'$window'）"
        try { $Process.Kill(); $Process.WaitForExit(15000) | Out-Null } catch { }
        return $null
    }
    Write-Diag "$Label 用时 $([int]$watch.Elapsed.TotalSeconds) 秒，退出码 $($Process.ExitCode)"
    return $Process.ExitCode
}

$variants = @(
    @{ Id = 'FrameworkDependent'; File = 'framework-dependent' },
    @{ Id = 'SelfContained'; File = 'self-contained' }
)

# 安装器会拒绝覆盖正在运行的 ComMap（见 installer/ComMap.nsi 的 CheckAppNotRunning），
# 上一个冒烟步骤可能留下进程，先清理干净再安装。
Get-Process -Name 'ComMap' -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

foreach ($variant in $variants) {
    $id = $variant.Id
    $setupPath = Join-Path $InstallerDir "ComMap-$Version-$($variant.File)-setup.exe"
    if (-not (Test-Path $setupPath)) {
        Fail-Step "找不到安装包：$setupPath" '安装包缺失'
    }
    $setup = (Resolve-Path $setupPath).Path
    $installDir = Join-Path $env:LOCALAPPDATA "ComMap\$id"
    $uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ComMap-$id"

    Write-Diag "===== $id ====="
    Write-Diag "安装包：$setup"
    Write-Diag "安装目录：$installDir"

    if (Test-Path $installDir) {
        Remove-Item -Recurse -Force $installDir -ErrorAction SilentlyContinue
    }

    Write-Diag "正在静默安装 $id ..."
    $proc = Start-Process -FilePath $setup -ArgumentList '/S' -PassThru
    $code = Wait-ProcessExit $proc $InstallTimeoutSeconds "静默安装（$id）"
    if ($null -eq $code) {
        # 超时：输出现场，用于判断是卡在解包、安装节还是等待交互。
        $scene = @()
        $scene += "安装目录是否存在：$(Test-Path $installDir)"
        $scene += '安装目录内容：'
        $scene += (Get-ChildItem -Path $installDir -Recurse -Force -ErrorAction SilentlyContinue |
                    Select-Object -First 20 -ExpandProperty FullName)
        $scene += "NSIS 临时目录：$((Get-ChildItem -Path $env:TEMP -Directory -Filter 'ns*' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName) -join ', ')"
        Fail-Step ("$id 静默安装超时（$InstallTimeoutSeconds 秒未退出）。`r`n" + ($scene -join "`r`n"))
    }
    if ($code -ne 0) {
        Fail-Step "$id 静默安装失败，退出码 $code"
    }

    $exe = Join-Path $installDir 'ComMap.exe'
    if (-not (Test-Path $exe)) {
        $listing = (Get-ChildItem -Path $installDir -Recurse -Force -ErrorAction SilentlyContinue |
                    Select-Object -First 20 -ExpandProperty FullName) -join "`r`n"
        Fail-Step ("$id 安装后未找到 ComMap.exe。`r`n安装目录内容：`r`n$listing")
    }
    if (-not (Test-Path $uninstallKey)) {
        Fail-Step "$id 安装后未写入卸载注册表项：$uninstallKey"
    }
    $props = Get-ItemProperty -Path $uninstallKey -ErrorAction SilentlyContinue
    Write-Diag "$id 安装完成：DisplayName=$($props.DisplayName)，DisplayVersion=$($props.DisplayVersion)"

    Write-Diag "正在静默卸载 $id ..."
    $uninstallExe = Join-Path $installDir 'Uninstall.exe'
    if (-not (Test-Path $uninstallExe)) {
        Fail-Step "$id 安装目录内缺少 Uninstall.exe：$uninstallExe"
    }
    $un = Start-Process -FilePath $uninstallExe -ArgumentList '/S' -PassThru
    $unCode = Wait-ProcessExit $un $UninstallTimeoutSeconds "静默卸载（$id）"
    if ($null -eq $unCode) {
        Fail-Step "$id 静默卸载超时（$UninstallTimeoutSeconds 秒未退出）"
    }
    if ($unCode -ne 0) {
        Fail-Step "$id 静默卸载失败，退出码 $unCode"
    }

    # NSIS 卸载器会把自己复制到临时目录再执行，收尾需要一点时间；
    # 实时扫描也可能短暂占用文件，因此轮询等待而不是固定 sleep。
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        if (-not (Test-Path $exe) -and -not (Test-Path $uninstallKey)) { break }
        Start-Sleep -Seconds 2
    }
    $left = @()
    if (Test-Path $exe) { $left += "残留文件：$exe" }
    if (Test-Path $uninstallKey) { $left += "残留注册表项：$uninstallKey" }
    if ($left.Count -gt 0) {
        $listing = (Get-ChildItem -Path $installDir -Recurse -Force -ErrorAction SilentlyContinue |
                    Select-Object -First 20 -ExpandProperty FullName) -join "`r`n"
        Fail-Step ("$id 卸载校验失败：`r`n" + ($left -join "`r`n") + "`r`n安装目录残留：`r`n" + $listing)
    }
    Write-Diag "$id 卸载校验通过"
}

Write-Diag '两个变体的静默安装 / 卸载冒烟测试全部通过。'
