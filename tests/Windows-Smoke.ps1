<#
.SYNOPSIS
    WinDiskLens Windows 10 隔离目录实机冒烟测试脚本
.DESCRIPTION
    在显式指定的空隔离目录中创建合成普通文件、硬链接与稀疏文件，验证 Win32 原生枚举与去重。
    严禁传入盘符根目录或现有非测试目录。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$IsolatedTestDir,

    [Parameter(Mandatory = $true)]
    [string]$OutputRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$fullTestDir = [System.IO.Path]::GetFullPath($IsolatedTestDir)
if ($fullTestDir -match '^[A-Za-z]:\\?$') {
    Write-Error '拒绝使用盘符根目录作为冒烟测试目录！'
    exit 4
}
if ((Test-Path -LiteralPath $fullTestDir) -and (@(Get-ChildItem -LiteralPath $fullTestDir -Force).Count -gt 0)) {
    Write-Error "隔离测试目录必须为空或尚不存在: $fullTestDir"
    exit 4
}

New-Item -ItemType Directory -Path $fullTestDir -Force | Out-Null
$subA = Join-Path $fullTestDir 'DirA'
$subB = Join-Path $fullTestDir 'DirB'
New-Item -ItemType Directory -Path $subA, $subB -Force | Out-Null

# 1. Create a 1 MiB normal file + hardlink in DirB
$orig = Join-Path $subA 'normal_1mb.bin'
$link = Join-Path $subB 'hardlink_1mb.bin'
$buf = New-Object byte[] (1024 * 1024)
[System.IO.File]::WriteAllBytes($orig, $buf)
cmd /c mklink /H "$link" "$orig" | Out-Null

# 2. Create a sparse file (logical 16 MiB, allocated 0)
$sparse = Join-Path $subA 'sparse_16mb.bin'
fsutil file createnew "$sparse" 16777216 | Out-Null
fsutil sparse setflag "$sparse" | Out-Null
fsutil sparse setrange "$sparse" 0 16777216 | Out-Null

$RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Write-Host "开始运行 Windows 隔离冒烟扫描: $fullTestDir" -ForegroundColor Cyan
& (Join-Path $RepoRoot 'src\Invoke-WinDiskLens.ps1') -SmokeIsolatedRoot $fullTestDir -OutputRoot $OutputRoot -NoOpen
$code = $LASTEXITCODE
Write-Host "冒烟测试结束，退出码: $code。测试目录保留供复核: $fullTestDir" -ForegroundColor Green
exit $code
