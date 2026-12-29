<#
.SYNOPSIS
    WinDiskLens Windows PowerShell 5.1 自动化回归测试入口
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$TestsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $TestsDir
$SrcDir = Join-Path $RepoRoot 'src'
$runTag = (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + ([Guid]::NewGuid().ToString('N').Substring(0, 6))
$OutRoot = Join-Path $RepoRoot ("out\ps-tests\" + $runTag)
New-Item -ItemType Directory -Path $OutRoot -Force | Out-Null

$passed = 0
$failed = 0

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if ($Condition) {
        Write-Host "  [PASS] $Message" -ForegroundColor Green
        $script:passed++
    } else {
        Write-Host "  [FAIL] $Message" -ForegroundColor Red
        $script:failed++
    }
}

Write-Host '=== 1. 编译 C# 5 核心与分析内核 ===' -ForegroundColor Cyan
$csFiles = @(
    (Join-Path $SrcDir 'Core\Models.cs'),
    (Join-Path $SrcDir 'Core\Native.cs'),
    (Join-Path $SrcDir 'Core\Walker.cs'),
    (Join-Path $SrcDir 'Core\Ledger.cs'),
    (Join-Path $SrcDir 'Analysis\Classifier.cs'),
    (Join-Path $SrcDir 'Analysis\Attribution.cs'),
    (Join-Path $SrcDir 'Analysis\Residuals.cs'),
    (Join-Path $SrcDir 'Analysis\Advice.cs')
)
Add-Type -Path $csFiles -ErrorAction Stop
Assert-True ($null -ne ('WinDiskLens.Core.SpaceLedger' -as [type])) 'C# 5 核心与分析程序集编译成功'

Write-Host '=== 2. 核心账本硬链接去重与负差测试 (T02 / T04 / T06) ===' -ForegroundColor Cyan
$GiB = [int64]1073741824
$ledger = New-Object WinDiskLens.Core.SpaceLedger('C:\', 'VOL001')

# T04: Same file (volumeSerial+fileId) at two paths, 4 GiB each -> shared node 4 GiB, accounted 4 GiB
$e1 = New-Object WinDiskLens.Core.EnumeratedEntry
$e1.DisplayPath = 'C:\DirA\shared.bin'; $e1.ParentPath = 'C:\DirA'; $e1.Name = 'shared.bin'
$e2 = New-Object WinDiskLens.Core.EnumeratedEntry
$e2.DisplayPath = 'C:\DirB\shared.bin'; $e2.ParentPath = 'C:\DirB'; $e2.Name = 'shared.bin'

$m = New-Object WinDiskLens.Core.FileMetadataResult
$m.Success = $true; $m.VolumeSerial = 'VOL001'; $m.FileId = 'FID_SHARED'; $m.LinkCount = 2; $m.AllocatedBytes = 4 * $GiB; $m.LogicalBytes = 4 * $GiB; $m.AllocationSource = 'FileStandardInfo.AllocationSize'

$ledger.RecordFile($e1, $m)
$ledger.RecordFile($e2, $m)

Assert-True ($ledger.ComputeAccountedBytes() -eq (4 * $GiB)) 'T04: 双路径硬链接仅计入一次 (4 GiB)'
Assert-True ($ledger.SharedVirtualNode.ExclusiveBytes -eq (4 * $GiB)) 'T04: 共享对象虚拟节点记入 4 GiB'

# T02: Negative difference check
$s = New-Object WinDiskLens.Core.VolumeSnapshot
$s.CapacityBytes = 100 * $GiB; $s.FreeBytes = 98 * $GiB; $s.AvailableBytes = 98 * $GiB
$rec = $ledger.Reconcile($s, $s)
Assert-True ($rec.DifferenceBytes -eq (-2 * $GiB)) 'T02: 负差保留符号 (-2 GiB)'
Assert-True ($rec.NegativeDifference -eq $true) 'T02: 负差标记 NegativeDifference=true'

Write-Host '=== 3. 模拟模式端到端报告生成测试 ===' -ForegroundColor Cyan
$baselineFixture = Join-Path $TestsDir 'fixtures\baseline.json'
if (Test-Path -LiteralPath $baselineFixture) {
    & (Join-Path $SrcDir 'Invoke-WinDiskLens.ps1') -Fixture $baselineFixture -OutputRoot $OutRoot -NoOpen
    Assert-True ($LASTEXITCODE -eq 0) 'Fixture baseline 运行退出码为 0'
}

Write-Host "=== 测试完成: PASS=$passed, FAIL=$failed ===" -ForegroundColor Cyan
if ($failed -gt 0) { exit 1 }
exit 0
