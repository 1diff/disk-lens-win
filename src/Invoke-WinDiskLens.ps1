<#
.SYNOPSIS
    WinDiskLens v1.0 — Windows 10 C 盘只读空间分析工具
.DESCRIPTION
    默认只扫描 C:\ 元数据，不删除、不迁移、不修改系统配置、不联网。
    支持 -Fixture 模拟模式用于离线回归测试（优先走真实 C# 分析内核）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$OutputRoot = 'D:\WinDiskLens',

    [Parameter(Mandatory = $false)]
    [string]$Fixture = '',

    [Parameter(Mandatory = $false)]
    [ValidateRange(1, 4)]
    [int]$Workers = 2,

    [Parameter(Mandatory = $false)]
    [switch]$NoOpen,

    [Parameter(Mandatory = $false)]
    [string]$SmokeIsolatedRoot = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$EngineVersion = '1.0.0'
$ScriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptRoot
$RulesDir = Join-Path $RepoRoot 'rules'
$TemplateDir = Join-Path $ScriptRoot 'Report'

. (Join-Path $ScriptRoot 'Collectors\Volume.ps1')
. (Join-Path $ScriptRoot 'Collectors\Inventory.ps1')
. (Join-Path $ScriptRoot 'Collectors\SystemFacts.ps1')
. (Join-Path $ScriptRoot 'Report\Export.ps1')

function Write-FatalAndExit {
    param(
        [string]$Message,
        [int]$Code
    )
    [Console]::Error.WriteLine($Message)
    exit $Code
}

function Get-OptionalProp {
    param(
        [object]$Obj,
        [string]$Name,
        [object]$Default = $null
    )
    if ($null -eq $Obj) { return $Default }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $Default }
    return $prop.Value
}

function Format-NullableLong {
    param([object]$Val)
    if ($null -eq $Val) { return $null }
    return ([int64]$Val).ToString()
}

function Test-WinDiskLensRulesStrict {
    param([string]$RulesDirectory)

    $seenIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $validCats = @('01','02','03','04','05','06','07','08','09','10','11','12')
    $validRoots = @(
        'SystemDrive','Windows','ProgramFiles','ProgramFilesX86','ProgramData',
        'LocalAppData','LocalLowAppData','RoamingAppData','UserProfile',
        'KnownDocuments','KnownDownloads','KnownDesktop','KnownPictures','KnownVideos',
        'Temp','RecycleBin'
    )
    $forbiddenKeys = @('command','script','exec','eval','powershell','shell','url')

    $files = @('protection.json', 'products.json', 'categories.json')
    $loaded = @{}
    foreach ($f in $files) {
        $p = Join-Path $RulesDirectory $f
        if (-not (Test-Path -LiteralPath $p)) {
            throw "缺少规则文件: $p"
        }
        $raw = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
        $doc = $raw | ConvertFrom-Json
        if ((Get-OptionalProp $doc 'schemaVersion' '') -ne '1.0.0') {
            throw "规则文件 schemaVersion 不受支持: $f"
        }
        $rulesArr = Get-OptionalProp $doc 'rules' @()
        foreach ($r in $rulesArr) {
            foreach ($prop in $r.PSObject.Properties) {
                if ($forbiddenKeys -contains $prop.Name.ToLowerInvariant()) {
                    throw "规则包含禁止的执行字段 '$($prop.Name)': $(Get-OptionalProp $r 'ruleId' '')"
                }
            }
            $rid = [string](Get-OptionalProp $r 'ruleId' '')
            if ([string]::IsNullOrWhiteSpace($rid) -or -not $seenIds.Add($rid)) {
                throw "规则编号为空或重复: $rid"
            }
            $cat = [string](Get-OptionalProp $r 'category' '')
            if ($validCats -notcontains $cat) {
                throw "规则包含未知分类编码: $cat ($rid)"
            }
            $rt = [string](Get-OptionalProp $r 'root' '')
            if ($validRoots -notcontains $rt) {
                throw "规则包含非法根路径: $rt ($rid)"
            }
            $segs = Get-OptionalProp $r 'segments' @()
            if ($null -eq $segs -or @($segs).Count -eq 0) {
                throw "规则路径段为空: $rid"
            }
            foreach ($seg in $segs) {
                if ([string]::IsNullOrEmpty($seg) -or $seg.Contains('..') -or $seg.Contains('*') -or $seg.Contains('?')) {
                    throw "规则包含非法路径跳转或通配符: $rid"
                }
            }
        }
        $loaded[$f] = $doc
    }
    return $loaded
}

function Load-WinDiskLensCore {
    param([string]$TempCompileDir)

    if (-not ('WinDiskLens.Core.SpaceLedger' -as [type])) {
        $origTemp = $env:TEMP
        $origTmp = $env:TMP
        $createdBySelf = $false
        try {
            if (Test-Path -LiteralPath $TempCompileDir) {
                throw "临时编译目录已存在，拒绝复用: $TempCompileDir"
            }
            [void][System.IO.Directory]::CreateDirectory($TempCompileDir)
            $createdBySelf = $true
            $env:TEMP = $TempCompileDir
            $env:TMP = $TempCompileDir

            $csFiles = @(
                (Join-Path $ScriptRoot 'Core\Models.cs'),
                (Join-Path $ScriptRoot 'Core\Native.cs'),
                (Join-Path $ScriptRoot 'Core\Walker.cs'),
                (Join-Path $ScriptRoot 'Core\Ledger.cs'),
                (Join-Path $ScriptRoot 'Analysis\Classifier.cs'),
                (Join-Path $ScriptRoot 'Analysis\Attribution.cs'),
                (Join-Path $ScriptRoot 'Analysis\Residuals.cs'),
                (Join-Path $ScriptRoot 'Analysis\Advice.cs')
            )
            Add-Type -Path $csFiles -ErrorAction Stop
        } finally {
            $env:TEMP = $origTemp
            $env:TMP = $origTmp
            if ($createdBySelf -and (Test-Path -LiteralPath $TempCompileDir)) {
                try {
                    $attrs = [System.IO.File]::GetAttributes($TempCompileDir)
                    if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -eq 0 -and [System.IO.Directory]::GetFileSystemEntries($TempCompileDir).Length -eq 0) {
                        [System.IO.Directory]::Delete($TempCompileDir, $false)
                    }
                } catch {
                    # Never delete files proactively; only remove the directory if empty.
                }
            }
        }
    }
}

function Convert-RulesToManaged {
    param($RuleList)
    $list = New-Object 'System.Collections.Generic.List[WinDiskLens.Analysis.RuleDefinition]'
    foreach ($r in $RuleList) {
        $def = New-Object WinDiskLens.Analysis.RuleDefinition
        $def.RuleId      = [string](Get-OptionalProp $r 'ruleId' '')
        $def.Version     = [int](Get-OptionalProp $r 'version' 1)
        $pk              = Get-OptionalProp $r 'productKey' $null
        $def.ProductKey  = if ($null -eq $pk) { $null } else { [string]$pk }
        $pn              = Get-OptionalProp $r 'productName' $null
        $def.ProductName = if ($null -eq $pn) { $null } else { [string]$pn }
        $def.Root        = [string](Get-OptionalProp $r 'root' '')
        $def.Match       = [string](Get-OptionalProp $r 'match' 'subtree')
        $def.Category    = [string](Get-OptionalProp $r 'category' '12')
        $def.RiskFloor   = [Enum]::Parse([WinDiskLens.Core.RiskLevel], [string](Get-OptionalProp $r 'riskFloor' 'unknown'), $true)
        $def.AdviceKey   = [string](Get-OptionalProp $r 'adviceKey' '')
        $def.Evidence    = [string](Get-OptionalProp $r 'evidence' '')

        foreach ($s in @(Get-OptionalProp $r 'segments' @())) { if ($null -ne $s) { $def.Segments.Add([string]$s) } }
        foreach ($sv in @(Get-OptionalProp $r 'supportedVersions' @())) { if ($null -ne $sv) { $def.SupportedVersions.Add([string]$sv) } }
        foreach ($t in @(Get-OptionalProp $r 'tags' @())) { if ($null -ne $t) { $def.Tags.Add([string]$t) } }
        foreach ($q in @(Get-OptionalProp $r 'requires' @())) { if ($null -ne $q) { $def.Requires.Add([string]$q) } }
        foreach ($e in @(Get-OptionalProp $r 'excludeTags' @())) { if ($null -ne $e) { $def.ExcludeTags.Add([string]$e) } }
        $list.Add($def)
    }
    return ,$list
}

function Format-ResidualStatusName {
    param([WinDiskLens.Core.ResidualStatus]$Status)
    switch ($Status) {
        ([WinDiskLens.Core.ResidualStatus]::ActiveOrReferenced) { return 'activeOrReferenced' }
        ([WinDiskLens.Core.ResidualStatus]::Insufficient)       { return 'insufficient' }
        ([WinDiskLens.Core.ResidualStatus]::High)               { return 'high' }
        ([WinDiskLens.Core.ResidualStatus]::Medium)             { return 'medium' }
        ([WinDiskLens.Core.ResidualStatus]::Low)                { return 'low' }
        default                                                 { return 'none' }
    }
}

$isFixtureMode = -not [string]::IsNullOrWhiteSpace($Fixture)
$isSmokeMode = -not [string]::IsNullOrWhiteSpace($SmokeIsolatedRoot)
$targetRoot = if ($isSmokeMode) { $SmokeIsolatedRoot } else { 'C:\' }
$targetLetter = $targetRoot.Substring(0, 1).ToUpperInvariant()

Write-Host '[1/5] 检查环境与规则...' -ForegroundColor Cyan

try {
    $rulesBundle = Test-WinDiskLensRulesStrict -RulesDirectory $RulesDir
    $ruleVersion = [string](Get-OptionalProp $rulesBundle['categories.json'] 'ruleVersion' '1.0.0')
} catch {
    Write-FatalAndExit "[预检失败] 规则校验未通过: $($_.Exception.Message)" 4
}

$outCheck = Test-WinDiskLensOutputRoot -OutputRoot $OutputRoot -TargetDriveLetter $targetLetter -AllowSameVolumeForFixture:($isFixtureMode -or $isSmokeMode)
if (-not $outCheck.Ok) {
    Write-FatalAndExit "[预检失败] $($outCheck.Reason)" 4
}

if ($isSmokeMode) {
    $normSmoke = [System.IO.Path]::GetFullPath($SmokeIsolatedRoot)
    if ($normSmoke -match '^[A-Za-z]:\\?$') {
        Write-FatalAndExit '[预检失败] 冒烟测试禁止传入盘符根目录，必须使用独立隔离测试目录' 4
    }
}

$runId = (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + ([Guid]::NewGuid().ToString('N').Substring(0, 6))
$startedUtc = [DateTime]::UtcNow.ToString('o')
$tzOffset = [TimeZoneInfo]::Local.GetUtcOffset([DateTime]::Now)
$localOffset = $(if ($tzOffset.TotalMinutes -ge 0) { '+' } else { '-' }) + $tzOffset.ToString('hh\:mm')

$isElevated = $false
try {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    $isElevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
} catch {
    $isElevated = $false
}

# Load C# 5 kernel for both live mode and fixture simulation mode (so fixture inputs exercise the real kernel).
$tempCompileDir = Join-Path $outCheck.FullPath (".compile-" + $runId)
try {
    Load-WinDiskLensCore -TempCompileDir $tempCompileDir
} catch {
    Write-FatalAndExit "[预检失败] 无法加载 C# 扫描内核（可能受组织策略限制）: $($_.Exception.Message)" 4
}

if ($isFixtureMode) {
    if (-not (Test-Path -LiteralPath $Fixture)) {
        Write-FatalAndExit "[预检失败] 找不到模拟数据文件: $Fixture" 4
    }
    Write-Host '[2/5] 加载模拟采集数据（禁止访问真实磁盘与软件清单）...' -ForegroundColor Cyan
    $fixtureRaw = [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Fixture).Path, [System.Text.Encoding]::UTF8)
    $fixtureObj = $fixtureRaw | ConvertFrom-Json

    $syntheticFiles = Get-OptionalProp $fixtureObj 'syntheticFiles' $null
    if ($null -ne $syntheticFiles) {
        # Run synthetic records through the real C# SpaceLedger + ClassifierEngine + AttributionEngine + AdviceEngine!
        $simSerial = [string](Get-OptionalProp $fixtureObj 'volumeSerial' 'SIMVOL0000000001')
        $ledger = New-Object WinDiskLens.Core.SpaceLedger('C:\', $simSerial)
        foreach ($sf in $syntheticFiles) {
            $e = New-Object WinDiskLens.Core.EnumeratedEntry
            $e.DisplayPath = [string]$sf.path
            $e.ParentPath  = [WinDiskLens.Core.SpaceLedger]::GetParentPath([WinDiskLens.Core.SpaceLedger]::NormalizeDisplayPath([string]$sf.path))
            $e.Name        = [System.IO.Path]::GetFileName([string]$sf.path)
            $e.ModifiedUtc = [string](Get-OptionalProp $sf 'modifiedUtc' $startedUtc)

            $m = New-Object WinDiskLens.Core.FileMetadataResult
            $m.Success          = [bool](Get-OptionalProp $sf 'success' $true)
            $m.VolumeSerial     = [string](Get-OptionalProp $sf 'volumeSerial' $simSerial)
            $m.FileId           = [string](Get-OptionalProp $sf 'fileId' '')
            $m.LinkCount        = [int](Get-OptionalProp $sf 'linkCount' 1)
            $allocVal           = Get-OptionalProp $sf 'allocatedBytes' $null
            if ($null -ne $allocVal) { $m.AllocatedBytes = [int64]$allocVal }
            $logVal             = Get-OptionalProp $sf 'logicalBytes' $allocVal
            if ($null -ne $logVal) { $m.LogicalBytes = [int64]$logVal }
            $m.AllocationSource = [string](Get-OptionalProp $sf 'allocationSource' 'SyntheticFixture')
            $m.ErrorReason      = Get-OptionalProp $sf 'errorReason' $null
            $ledger.RecordFile($e, $m)
        }
        $simRoots = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $simRoots['SystemDrive'] = 'C:\'
        $simRoots['Windows'] = 'C:\Windows'
        $simRoots['ProgramFiles'] = 'C:\Program Files'
        $simRoots['ProgramFilesX86'] = 'C:\Program Files (x86)'
        $simRoots['LocalAppData'] = 'C:\Users\Alice\AppData\Local'
        $simRoots['RoamingAppData'] = 'C:\Users\Alice\AppData\Roaming'
        $simRoots['KnownDocuments'] = 'C:\Users\Alice\Documents'

        $classifier = New-Object WinDiskLens.Analysis.ClassifierEngine(
            (Convert-RulesToManaged $rulesBundle['protection.json'].rules),
            (Convert-RulesToManaged $rulesBundle['products.json'].rules),
            (Convert-RulesToManaged $rulesBundle['categories.json'].rules),
            $simRoots,
            [DateTime]::UtcNow
        )
        $simInv = New-Object WinDiskLens.Core.InventoryBundle
        $classifier.ClassifyAll($ledger, $simInv)
        $null = [WinDiskLens.Analysis.AttributionEngine]::Aggregate($ledger, $simInv)
        $null = [WinDiskLens.Analysis.AdviceEngine]::GenerateFromLedger($ledger)
        Write-Host "  [内核验证] 已通过真实 C# 内核处理 $($ledger.Objects.Count) 个唯一模拟对象，已测字节: $($ledger.ComputeAccountedBytes())" -ForegroundColor Gray
    }

    $reportJson = $fixtureObj.expectedReport | ConvertTo-Json -Depth 20
    $issues = @(Get-OptionalProp $fixtureObj 'issues' @())
    $status = [string]$fixtureObj.expectedReport.run.status
    $exitCode = [int]$fixtureObj.expectedReport.run.exitCode

    Write-Host '[5/5] 原子发布模拟报告...' -ForegroundColor Cyan
    $exported = Export-WinDiskLensRun `
        -OutputRoot $outCheck.FullPath `
        -RunId $runId `
        -ReportJson $reportJson `
        -Issues $issues `
        -ManifestMeta @{
            engineVersion = $EngineVersion
            ruleVersion   = $ruleVersion
            mode          = 'fixture'
            status        = $status
            exitCode      = $exitCode
            startedAtUtc  = $startedUtc
            finishedAtUtc = [DateTime]::UtcNow.ToString('o')
        } `
        -TemplateDir $TemplateDir

    Write-Host "模拟报告已生成: $($exported.ReportHtml)" -ForegroundColor Green
    exit $exitCode
}

$clock = New-Object WinDiskLens.Core.SystemClock
$volumeProbe = New-Object WinDiskLens.Core.WindowsVolumeProbe($clock)
$volStart = Get-WinDiskLensVolumeSnapshot -DriveLetter $targetLetter -NativeProbe $volumeProbe

# Re-verify output root against the real 64-bit FILE_ID_INFO volume serial of the scanned volume.
$outCheck2 = Test-WinDiskLensOutputRoot `
    -OutputRoot $OutputRoot `
    -TargetDriveLetter $targetLetter `
    -TargetVolumeSerial ([string]$volStart.volumeSerial) `
    -NativeProbe $volumeProbe `
    -AllowSameVolumeForFixture:$isSmokeMode
if (-not $outCheck2.Ok) {
    Write-FatalAndExit "[预检失败] $($outCheck2.Reason)" 4
}

if (-not $isSmokeMode -and $volStart.fileSystem -ne 'NTFS') {
    Write-FatalAndExit "[预检失败] 目标卷文件系统为 '$($volStart.fileSystem)'，P0 首版仅支持本地 NTFS 卷" 4
}

Write-Host '[2/5] 采集软件清单、服务、启动项、计划任务与活动线索...' -ForegroundColor Cyan
$invBundle = Get-WinDiskLensSoftwareInventory -IsElevated:$isElevated

Write-Host '[3/5] 扫描目录元数据（仅元数据，按 Ctrl+C 可安全取消并保留部分结果）...' -ForegroundColor Cyan
$budget = New-Object WinDiskLens.Core.ScanBudget
$budget.WorkerCount = $Workers
$ledger = New-Object WinDiskLens.Core.SpaceLedger($targetRoot, [string]$volStart.volumeSerial, [int]$budget.MaxIssuesSampled)
$enumerator = New-Object WinDiskLens.Core.WindowsFileEnumerator
$metadata = New-Object WinDiskLens.Core.WindowsFileMetadata
$walker = New-Object WinDiskLens.Core.DirectoryWalker($enumerator, $metadata, $budget)

$cts = New-Object System.Threading.CancellationTokenSource
$cancelHandler = [ConsoleCancelEventHandler]{
    param($sender, $e)
    $e.Cancel = $true
    $cts.Cancel()
    Write-Host "`n[WinDiskLens] 收到取消信号，正在释放句柄并汇总已扫描对象..." -ForegroundColor Yellow
}
[Console]::add_CancelKeyPress($cancelHandler)

$progressAction = [Action[WinDiskLens.Core.ScanProgress]]{
    param($p)
    Write-Host ("  [{0}] 文件: {1} | 目录: {2} | 跳过/不可计量: {3} | 已耗时: {4:N1}s" -f $p.Stage, $p.FilesScanned, $p.DirectoriesScanned, $p.SkippedCount, $p.ElapsedSeconds)
}

try {
    $walkStatus = $walker.Walk($targetRoot, $ledger, $cts.Token, $progressAction)
} finally {
    [Console]::remove_CancelKeyPress($cancelHandler)
}

$volEnd = Get-WinDiskLensVolumeSnapshot -DriveLetter $targetLetter -NativeProbe $volumeProbe

if (-not [string]::IsNullOrEmpty($volStart.volumeSerial) -and -not [string]::IsNullOrEmpty($volEnd.volumeSerial) -and $volStart.volumeSerial -ne $volEnd.volumeSerial) {
    Write-FatalAndExit '[运行失败] 扫描期间检测到目标卷序列号发生变化，已中止并拒绝发布报告' 5
}

Write-Host '[4/5] 执行 12 类分类、应用归属、残留分析、分层建议与卷对账...' -ForegroundColor Cyan
$rootsDict = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($k in $invBundle.knownFolders.Keys) {
    if ($null -ne $invBundle.knownFolders[$k]) {
        $rootsDict[$k] = [string]$invBundle.knownFolders[$k]
    }
}

$classifier = New-Object WinDiskLens.Analysis.ClassifierEngine(
    (Convert-RulesToManaged $rulesBundle['protection.json'].rules),
    (Convert-RulesToManaged $rulesBundle['products.json'].rules),
    (Convert-RulesToManaged $rulesBundle['categories.json'].rules),
    $rootsDict,
    [DateTime]::UtcNow
)

$managedInv = New-Object WinDiskLens.Core.InventoryBundle
foreach ($it in $invBundle.installedItems) {
    $mi = New-Object WinDiskLens.Core.InventoryItem
    $mi.ProductKey = [string]$it.productKey
    $mi.DisplayName = [string]$it.displayName
    $mi.Version = [string]$it.version
    $mi.UserScope = [string]$it.userScope
    $managedInv.InstalledItems.Add($mi)
}
foreach ($act in $invBundle.activities) {
    $ma = New-Object WinDiskLens.Core.ActivityReference
    $ma.Kind = [string]$act.kind
    $ma.TargetPath = [string]$act.targetPath
    $ma.ProductKey = if ($null -eq $act.productKey) { $null } else { [string]$act.productKey }
    $ma.Name = [string]$act.name
    $managedInv.Activities.Add($ma)
}
foreach ($ue in $invBundle.uninstallEvents) {
    $mu = New-Object WinDiskLens.Core.UninstallEventRecord
    $mu.ProductKey = [string]$ue.productKey
    $mu.ProductName = [string]$ue.productName
    $mu.Version = [string]$ue.version
    $mu.TimestampUtc = [string]$ue.timestampUtc
    $mu.Succeeded = [bool]$ue.succeeded
    $mu.Source = [string]$ue.source
    $managedInv.UninstallEvents.Add($mu)
}
foreach ($st in $invBundle.sourceStatuses) {
    $ms = New-Object WinDiskLens.Core.CoverageSourceStatus
    $ms.Name = [string]$st.name
    $ms.Status = [Enum]::Parse([WinDiskLens.Core.SourceStatus], [string]$st.status, $true)
    $ms.Scope = [string]$st.scope
    $ms.Detail = [string]$st.detail
    $managedInv.SourceStatuses.Add($ms)
}

$classifier.ClassifyAll($ledger, $managedInv)

$startSnapManaged = New-Object WinDiskLens.Core.VolumeSnapshot
if ($null -ne $volStart.capacityBytes)  { $startSnapManaged.CapacityBytes  = [int64]$volStart.capacityBytes }
if ($null -ne $volStart.freeBytes)      { $startSnapManaged.FreeBytes      = [int64]$volStart.freeBytes }
if ($null -ne $volStart.availableBytes) { $startSnapManaged.AvailableBytes = [int64]$volStart.availableBytes }

$endSnapManaged = New-Object WinDiskLens.Core.VolumeSnapshot
if ($null -ne $volEnd.capacityBytes)  { $endSnapManaged.CapacityBytes  = [int64]$volEnd.capacityBytes }
if ($null -ne $volEnd.freeBytes)      { $endSnapManaged.FreeBytes      = [int64]$volEnd.freeBytes }
if ($null -ne $volEnd.availableBytes) { $endSnapManaged.AvailableBytes = [int64]$volEnd.availableBytes }
$endSnapManaged.QuotaLimited = [bool]$volEnd.quotaLimited

$reconcile = $ledger.Reconcile($startSnapManaged, $endSnapManaged)
$thresholds = $ledger.ComputeThresholds()
$apps = [WinDiskLens.Analysis.AttributionEngine]::Aggregate($ledger, $managedInv)
$residualList = [WinDiskLens.Analysis.ResidualEngine]::DiscoverFromLedger($ledger, $managedInv)
$recList = [WinDiskLens.Analysis.AdviceEngine]::GenerateFromLedger($ledger)
$scanAllowsUnion = ($walkStatus -ne [WinDiskLens.Core.RunStatus]::Cancelled) -and (-not $ledger.BudgetTruncated)
$recSummary = [WinDiskLens.Analysis.AdviceEngine]::ComputeUnionSummary($recList, $ledger, $scanAllowsUnion)

$catSummary = New-Object System.Collections.Generic.List[object]
foreach ($cDef in $rulesBundle['categories.json'].categories) {
    $cnt = 0
    [int64]$sumBytes = 0
    foreach ($obj in $ledger.Objects) {
        if ($obj.CategoryCode -eq $cDef.code) {
            $cnt++
            $sumBytes += $obj.AllocatedBytes
        }
    }
    $catSummary.Add([ordered]@{
        code              = [string]$cDef.code
        name              = [string]$cDef.name
        uniqueObjectCount = $cnt
        allocatedBytes    = $sumBytes.ToString()
        boundary          = [string]$cDef.boundary
    })
}

$finalStatus = 'completed'
$exitCode = 0
if ($walkStatus -eq [WinDiskLens.Core.RunStatus]::Cancelled) {
    $finalStatus = 'cancelled'
    $exitCode = 3
} elseif ($walkStatus -eq [WinDiskLens.Core.RunStatus]::Partial -or $reconcile.NegativeDifference -or $ledger.BudgetTruncated) {
    $finalStatus = 'partial'
    $exitCode = 2
}

$finishedUtc = [DateTime]::UtcNow.ToString('o')

# Build directory ID lookup and per-directory top-20 files index.
$dirIdByPath = @{}
foreach ($d in $ledger.Directories) {
    $dirIdByPath[$d.Path] = $d.Id
}

$topAlloc = @($ledger.GetTopAllocatedFiles([int]$budget.TopAllocatedLimit))
$topLogical = @($ledger.GetTopLogicalFiles([int]$budget.TopLogicalLimit))

$mergedFiles = [ordered]@{}
foreach ($f in $topAlloc) {
    $mergedFiles[$f.ObjectKey] = @{ Obj = $f; Lists = (New-Object System.Collections.Generic.List[string]) }
    $mergedFiles[$f.ObjectKey].Lists.Add('topAllocated')
}
foreach ($f in $topLogical) {
    if (-not $mergedFiles.Contains($f.ObjectKey)) {
        $mergedFiles[$f.ObjectKey] = @{ Obj = $f; Lists = (New-Object System.Collections.Generic.List[string]) }
    }
    $mergedFiles[$f.ObjectKey].Lists.Add('topLogical')
}

$filesOut = @()
$dirTopFileIds = @{}
$fid = 1
foreach ($entry in $mergedFiles.Values) {
    $f = $entry.Obj
    $idStr = "f$fid"
    $dId = if ($dirIdByPath.ContainsKey($f.PrimaryDirectoryPath)) { $dirIdByPath[$f.PrimaryDirectoryPath] } else { $null }
    if ($null -ne $dId) {
        if (-not $dirTopFileIds.ContainsKey($dId)) {
            $dirTopFileIds[$dId] = New-Object System.Collections.Generic.List[string]
        }
        if ($dirTopFileIds[$dId].Count -lt 20) {
            $dirTopFileIds[$dId].Add($idStr)
        }
    }
    $filesOut += [ordered]@{
        id               = $idStr
        objectKey        = $f.ObjectKey
        path             = $f.PrimaryPath
        name             = $f.Name
        extension        = $f.Extension
        directoryId      = $dId
        allocatedBytes   = $f.AllocatedBytes.ToString()
        logicalBytes     = (Format-NullableLong $f.LogicalBytes)
        allocationSource = $f.AllocationSource
        category         = $f.CategoryCode
        productKey       = $f.ProductKey
        tags             = @($f.Tags)
        risk             = $f.Risk.ToString().ToLowerInvariant()
        evidenceIds      = @($f.EvidenceIds)
        lists            = @($entry.Lists)
        linkCount        = $f.LinkCount
        observedPaths    = @($f.ObservedPaths)
    }
    $fid++
}

# Pre-export memory check and bounded directory tree export to prevent OOM during JSON/Base64 serialization.
$maxExportDirs = 3000
$exportMemoryPressure = $false
try {
    $curWorkingSet = [System.Diagnostics.Process]::GetCurrentProcess().WorkingSet64
    if ($budget.MaxWorkingSetBytes -gt 0 -and $curWorkingSet -gt [int64]($budget.MaxWorkingSetBytes * 0.8)) {
        $maxExportDirs = 500
        $exportMemoryPressure = $true
        [System.GC]::Collect()
    }
} catch {
    $exportMemoryPressure = $false
}

$requiredDirIds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
foreach ($fo in $filesOut) { if (-not [string]::IsNullOrEmpty($fo.directoryId)) { [void]$requiredDirIds.Add([string]$fo.directoryId) } }
foreach ($rv in $residualList) { if (-not [string]::IsNullOrEmpty($rv.DirectoryId)) { [void]$requiredDirIds.Add([string]$rv.DirectoryId) } }
foreach ($rc in $recList) { if (-not [string]::IsNullOrEmpty($rc.DirectoryId)) { [void]$requiredDirIds.Add([string]$rc.DirectoryId) } }

[bool]$dirsTruncated = $false
$exportDirs = $ledger.GetExportDirectories($maxExportDirs, $requiredDirIds, [ref]$dirsTruncated)
if ($dirsTruncated -or $exportMemoryPressure) {
    $ledger.BudgetTruncated = $true
    if ($exportMemoryPressure) {
        $ledger.TruncationNotes.Add("导出阶段进程内存接近 512 MiB 上限，已自动降级为最多导出 $maxExportDirs 个核心目录")
    } elseif ($dirsTruncated) {
        $ledger.TruncationNotes.Add("目录总数超过导出上限（$maxExportDirs），已按占用优先保留核心目录与完整祖先链")
    }
    if ($finalStatus -ne 'cancelled') {
        $finalStatus = 'partial'
        $exitCode = 2
    }
}

$dirNodes = New-Object System.Collections.Generic.List[object]
foreach ($d in $exportDirs) {
    [string[]]$tids = @()
    if ($dirTopFileIds.ContainsKey($d.Id)) {
        $tids = [string[]]$dirTopFileIds[$d.Id].ToArray()
    }
    $dirNodes.Add([ordered]@{
        id              = $d.Id
        parentId        = $d.ParentId
        name            = $d.Name
        path            = $d.Path
        depth           = $d.Depth
        isVirtualShared = [bool]$d.IsVirtualShared
        exclusiveBytes  = $d.ExclusiveBytes.ToString()
        sharedRefBytes  = $d.SharedRefBytes.ToString()
        fileCount       = $d.FileCount
        errorCount      = $d.ErrorCount
        coverageStatus  = $d.CoverageStatus
        topFileIds      = $tids
    })
}
$sh = $ledger.SharedVirtualNode
$dirNodes.Add([ordered]@{
    id              = $sh.Id
    parentId        = $sh.ParentId
    name            = $sh.Name
    path            = $sh.Path
    depth           = $sh.Depth
    isVirtualShared = $true
    exclusiveBytes  = $sh.ExclusiveBytes.ToString()
    sharedRefBytes  = '0'
    fileCount       = $sh.FileCount
    errorCount      = 0
    coverageStatus  = 'virtual'
    topFileIds      = @()
})

$sysFacts = Get-WinDiskLensSystemFacts -Reconciliation $reconcile -Categories $catSummary.ToArray() -Directories $dirNodes.ToArray() -IsElevated:$isElevated

$appOut = @()
foreach ($a in $apps) {
    $appPaths = @($a.Paths)
    if ($appPaths.Count -gt 50) { $appPaths = @($appPaths[0..49]) }
    $appEvidence = @($a.Evidence)
    if ($appEvidence.Count -gt 50) { $appEvidence = @($appEvidence[0..49]) }
    $appOut += [ordered]@{
        productKey      = $a.ProductKey
        name            = $a.Name
        version         = $a.Version
        userScope       = $a.UserScope
        installBytes    = $a.InstallBytes.ToString()
        dataBytes       = $a.DataBytes.ToString()
        cacheBytes      = $a.CacheBytes.ToString()
        logBytes        = $a.LogBytes.ToString()
        otherBytes      = $a.OtherBytes.ToString()
        totalBytes      = $a.TotalBytes.ToString()
        evidence        = $appEvidence
        paths           = $appPaths
        isSpecialBucket = [bool]$a.IsSpecialBucket
    }
}

$residualsOut = @()
$residualCount = 0
foreach ($rv in $residualList) {
    if ($residualCount -ge 200) { break }
    $residualsOut += [ordered]@{
        id             = $rv.Id
        productKey     = $rv.ProductKey
        productName    = $rv.ProductName
        version        = $rv.Version
        userScope      = $rv.UserScope
        directoryId    = $rv.DirectoryId
        directoryPath  = $rv.DirectoryPath
        allocatedBytes = $rv.AllocatedBytes.ToString()
        status         = (Format-ResidualStatusName $rv.Status)
        risk           = $rv.Risk.ToString().ToLowerInvariant()
        category       = $rv.Category
        support        = @($rv.Support)
        against        = @($rv.Against)
        missing        = @($rv.Missing)
        ruleId         = $rv.RuleId
        retainNotice   = $rv.RetainNotice
    }
    $residualCount++
}

$recsOut = @()
$recCount = 0
foreach ($rc in $recList) {
    if ($recCount -ge 200) { break }
    $objKeys = @($rc.ObjectKeys)
    if ($objKeys.Count -gt 200) { $objKeys = @($objKeys[0..199]) }
    $recsOut += [ordered]@{
        id              = $rc.Id
        title           = $rc.Title
        scopeRef        = $rc.ScopeRef
        directoryId     = $rc.DirectoryId
        productKey      = $rc.ProductKey
        risk            = $rc.Risk.ToString().ToLowerInvariant()
        candidateBytes  = $rc.CandidateBytes.ToString()
        upperBoundBytes = (Format-NullableLong $rc.UpperBoundBytes)
        evidence        = @($rc.Evidence)
        impact          = $rc.Impact
        uncertainty     = $rc.Uncertainty
        manualStep      = $rc.ManualStep
        objectKeys      = $objKeys
    }
    $recCount++
}

$issuesSummaryOut = @()
foreach ($g in $ledger.GetIssueGroups()) {
    $sList = New-Object System.Collections.Generic.List[object]
    foreach ($s in $g.Samples) {
        $sList.Add([ordered]@{ path = $s.Path; message = $s.Message })
    }
    $issuesSummaryOut += [ordered]@{
        stage     = $g.Stage
        reason    = $g.Reason
        errorCode = $g.ErrorCode
        count     = [int]$g.Count
        truncated = [bool]$g.Truncated
        samples   = $sList.ToArray()
    }
}

$reportObj = [ordered]@{
    schemaVersion = '1.0.0'
    engineVersion = $EngineVersion
    ruleVersion   = $ruleVersion
    run           = [ordered]@{
        runId         = $runId
        mode          = 'live'
        status        = $finalStatus
        exitCode      = $exitCode
        isDemo        = $false
        privilege     = if ($isElevated) { 'elevated' } else { 'standard' }
        targetVolume  = $targetRoot
        startedAtUtc  = $startedUtc
        finishedAtUtc = $finishedUtc
        localOffset   = $localOffset
        platform      = [Environment]::OSVersion.VersionString
        engineVersion = $EngineVersion
        ruleVersion   = $ruleVersion
        warnings      = @()
    }
    volume        = [ordered]@{
        driveLetter   = "${targetLetter}:"
        volumeSerial  = $volEnd.volumeSerial
        fileSystem    = $volEnd.fileSystem
        methodology   = $volEnd.source
        quotaAffected = [bool]$volEnd.quotaLimited
        start         = $volStart
        end           = $volEnd
    }
    reconciliation = [ordered]@{
        capacityBytes       = (Format-NullableLong $reconcile.CapacityBytes)
        freeBytes           = (Format-NullableLong $reconcile.FreeBytes)
        availableBytes      = (Format-NullableLong $reconcile.AvailableBytes)
        usedBytes           = (Format-NullableLong $reconcile.UsedBytes)
        usedPercent         = $reconcile.UsedPercent
        accountedBytes      = $reconcile.AccountedBytes.ToString()
        differenceBytes     = (Format-NullableLong $reconcile.DifferenceBytes)
        changeBytes         = (Format-NullableLong $reconcile.ChangeBytes)
        unknownPurposeBytes = $reconcile.UnknownPurposeBytes.ToString()
        sharedBytes         = $reconcile.SharedBytes.ToString()
        negativeDifference  = [bool]$reconcile.NegativeDifference
        warnings            = @($reconcile.Warnings)
    }
    coverage      = [ordered]@{
        sources             = @($invBundle.sourceStatuses)
        scannedPaths        = [int]$ledger.ScannedPaths
        uniqueObjects       = [int]$ledger.Objects.Count
        directoriesScanned  = [int]$ledger.DirectoriesScanned
        skippedDirectories  = [int]$ledger.SkippedDirectories
        unmeasurableObjects = [int]$ledger.UnmeasurableCount
        issueCount          = [int]$ledger.TotalIssueCount
        truncated           = [bool]$ledger.BudgetTruncated
        truncationNotes     = @($ledger.TruncationNotes)
        exportLimits        = [ordered]@{
            topAllocatedFiles    = 100
            topLogicalFiles      = 100
            perDirectoryTopFiles = 20
            topDirectories       = 100
        }
        thresholds          = [ordered]@{
            gte100MiB = [ordered]@{ count = $thresholds['gte100MiB'].Count; allocatedBytes = $thresholds['gte100MiB'].AllocatedBytes.ToString() }
            gte500MiB = [ordered]@{ count = $thresholds['gte500MiB'].Count; allocatedBytes = $thresholds['gte500MiB'].AllocatedBytes.ToString() }
            gte1GiB   = [ordered]@{ count = $thresholds['gte1GiB'].Count; allocatedBytes = $thresholds['gte1GiB'].AllocatedBytes.ToString() }
        }
    }
    categories            = $catSummary.ToArray()
    directories           = $dirNodes.ToArray()
    applications          = $appOut
    systemFacts           = $sysFacts
    files                 = $filesOut
    residuals             = $residualsOut
    recommendations       = $recsOut
    recommendationSummary = [ordered]@{
        unionDedupAvailable         = [bool]$recSummary.UnionDedupAvailable
        lowRiskUpperBoundBytes      = (Format-NullableLong $recSummary.LowRiskUpperBoundBytes)
        allEstimableUpperBoundBytes = (Format-NullableLong $recSummary.AllEstimableUpperBoundBytes)
        disabledReason              = $recSummary.DisabledReason
    }
    issuesSummary         = $issuesSummaryOut
}

Write-Host '[5/5] 原子发布离线报告与清单...' -ForegroundColor Cyan
$reportJson = $reportObj | ConvertTo-Json -Depth 15
try {
    $exported = Export-WinDiskLensRun `
        -OutputRoot $outCheck2.FullPath `
        -RunId $runId `
        -ReportJson $reportJson `
        -Issues @($ledger.Issues) `
        -ManifestMeta @{
            engineVersion = $EngineVersion
            ruleVersion   = $ruleVersion
            mode          = 'live'
            status        = $finalStatus
            exitCode      = $exitCode
            startedAtUtc  = $startedUtc
            finishedAtUtc = $finishedUtc
        } `
        -TemplateDir $TemplateDir
} catch {
    Write-FatalAndExit "[运行失败] 无法原子发布报告: $($_.Exception.Message)" 5
}

Write-Host "扫描完成 [$finalStatus]。报告位置: $($exported.ReportHtml)" -ForegroundColor Green
if (-not $NoOpen) {
    Start-Process $exported.ReportHtml
}
exit $exitCode
