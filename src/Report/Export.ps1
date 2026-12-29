Set-StrictMode -Version Latest

function Test-WinDiskLensOutputRoot {
    param(
        [Parameter(Mandatory = $true)]
        [string]$OutputRoot,
        [Parameter(Mandatory = $true)]
        [string]$TargetDriveLetter,
        [Parameter(Mandatory = $false)]
        [string]$TargetVolumeSerial = '',
        [Parameter(Mandatory = $false)]
        [object]$NativeProbe = $null,
        [bool]$AllowSameVolumeForFixture = $false,
        [int64]$MinFreeBytes = 268435456
    )

    if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
        return [PSCustomObject]@{ Ok = $false; Reason = '输出路径不能为空' }
    }

    if ($OutputRoot.StartsWith('\\')) {
        return [PSCustomObject]@{ Ok = $false; Reason = '禁止输出到网络共享路径 (UNC)' }
    }

    $fullPath = [System.IO.Path]::GetFullPath($OutputRoot)
    $rootDrive = [System.IO.Path]::GetPathRoot($fullPath)
    if ([string]::IsNullOrWhiteSpace($rootDrive) -or -not (Test-Path -LiteralPath $rootDrive)) {
        return [PSCustomObject]@{ Ok = $false; Reason = "输出卷不存在: $rootDrive" }
    }

    # Check reparse points on OutputRoot, its Runs child, and every ancestor.
    $pathsToAudit = @($fullPath, (Join-Path $fullPath 'Runs'))
    foreach ($startPath in $pathsToAudit) {
        $probe = $startPath
        while (-not [string]::IsNullOrEmpty($probe)) {
            if (Test-Path -LiteralPath $probe) {
                $item = Get-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
                if ($null -ne $item -and (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)) {
                    return [PSCustomObject]@{ Ok = $false; Reason = "输出路径或其子目录/祖先包含重解析点/目录联接，已拒绝: $probe" }
                }
            }
            $parent = Split-Path -Path $probe -Parent
            if ($parent -eq $probe) { break }
            $probe = $parent
        }
    }

    $outLetter = $rootDrive.Substring(0, 1).ToUpperInvariant()
    $scanLetter = $TargetDriveLetter.Substring(0, 1).ToUpperInvariant()
    if (-not $AllowSameVolumeForFixture -and $outLetter -eq $scanLetter) {
        return [PSCustomObject]@{ Ok = $false; Reason = "正式扫描禁止输出到被扫描卷 (${scanLetter}:)，请指定 D 盘或其他非系统本地目录" }
    }

    try {
        $driveInfo = New-Object System.IO.DriveInfo($outLetter)
        if (-not $driveInfo.IsReady) {
            return [PSCustomObject]@{ Ok = $false; Reason = "输出卷未就绪: ${outLetter}:" }
        }
        if ($driveInfo.DriveType -eq [System.IO.DriveType]::Network) {
            return [PSCustomObject]@{ Ok = $false; Reason = "禁止输出到映射网络驱动器: ${outLetter}:" }
        }
        if ($driveInfo.AvailableFreeSpace -lt $MinFreeBytes) {
            return [PSCustomObject]@{ Ok = $false; Reason = "输出卷可用空间不足 256 MiB，已中止写入" }
        }
    } catch {
        return [PSCustomObject]@{ Ok = $false; Reason = "无法校验输出卷空间状态" }
    }

    # Compare actual 64-bit FILE_ID_INFO volume serial when available (catches subst/mount-point aliases to C:).
    if (-not $AllowSameVolumeForFixture -and -not [string]::IsNullOrEmpty($TargetVolumeSerial) -and $null -ne $NativeProbe) {
        $checkTarget = if (Test-Path -LiteralPath $fullPath) { $fullPath } else { $rootDrive }
        $outSerial = $NativeProbe.GetPathVolumeSerial64($checkTarget)
        if (-not [string]::IsNullOrEmpty($outSerial) -and $outSerial -ieq $TargetVolumeSerial) {
            return [PSCustomObject]@{ Ok = $false; Reason = "输出路径底层卷标识与被扫描卷相同（可能为卷挂载或 subst 别名），已拒绝写入" }
        }
    }

    return [PSCustomObject]@{ Ok = $true; FullPath = $fullPath; DriveLetter = $outLetter }
}

function Assert-WinDiskLensOutputSpace {
    param(
        [string]$DriveLetter,
        [int64]$AdditionalBytes = 0,
        [int64]$MinFreeBytes = 268435456
    )
    $driveInfo = New-Object System.IO.DriveInfo($DriveLetter)
    if (($driveInfo.AvailableFreeSpace - $AdditionalBytes) -lt $MinFreeBytes) {
        throw "写入期间输出卷剩余空间将低于 256 MiB 安全底线，已中止发布报告"
    }
}

function Export-WinDiskLensRun {
    param(
        [Parameter(Mandatory = $true)]
        [string]$OutputRoot,
        [Parameter(Mandatory = $true)]
        [string]$RunId,
        [Parameter(Mandatory = $true)]
        [string]$ReportJson,
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [array]$Issues,
        [Parameter(Mandatory = $true)]
        [hashtable]$ManifestMeta,
        [Parameter(Mandatory = $true)]
        [string]$TemplateDir,
        [int64]$MaxOutputBudgetBytes = 268435456
    )

    $runsDir = Join-Path $OutputRoot 'Runs'
    if (Test-Path -LiteralPath $runsDir) {
        $runsItem = Get-Item -LiteralPath $runsDir -Force -ErrorAction SilentlyContinue
        if ($null -ne $runsItem -and (($runsItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Runs 子目录为重解析点，拒绝写入: $runsDir"
        }
    }

    $runDir = Join-Path $runsDir $RunId
    if (Test-Path -LiteralPath $runDir) {
        throw "运行目录已存在，拒绝覆盖: $runDir"
    }
    New-Item -ItemType Directory -Path $runDir -Force | Out-Null

    $outLetter = ([System.IO.Path]::GetPathRoot([System.IO.Path]::GetFullPath($OutputRoot))).Substring(0, 1).ToUpperInvariant()
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [int64]$totalWritten = 0

    # 1. Write issues.jsonl via temp file then atomic rename.
    $sbIssues = New-Object System.Text.StringBuilder
    foreach ($iss in $Issues) {
        [void]$sbIssues.AppendLine(($iss | ConvertTo-Json -Compress -Depth 6))
    }
    $issuesText = $sbIssues.ToString()
    $issuesBytes = $utf8NoBom.GetByteCount($issuesText)
    Assert-WinDiskLensOutputSpace -DriveLetter $outLetter -AdditionalBytes $issuesBytes
    $totalWritten += $issuesBytes

    $issuesTmp = Join-Path $runDir 'issues.jsonl.tmp'
    $issuesFinal = Join-Path $runDir 'issues.jsonl'
    [System.IO.File]::WriteAllText($issuesTmp, $issuesText, $utf8NoBom)
    Move-Item -LiteralPath $issuesTmp -Destination $issuesFinal -Force

    # 2. Write report.json atomically.
    $reportBytes = $utf8NoBom.GetByteCount($ReportJson)
    if (($totalWritten + $reportBytes) -gt $MaxOutputBudgetBytes) {
        throw "输出体积超出 256 MiB 预算上限，已中止发布报告"
    }
    Assert-WinDiskLensOutputSpace -DriveLetter $outLetter -AdditionalBytes $reportBytes
    $totalWritten += $reportBytes

    $reportTmp = Join-Path $runDir 'report.json.tmp'
    $reportFinal = Join-Path $runDir 'report.json'
    [System.IO.File]::WriteAllText($reportTmp, $ReportJson, $utf8NoBom)
    Move-Item -LiteralPath $reportTmp -Destination $reportFinal -Force

    # 3. Build self-contained offline index.html with Base64-encoded UTF-8 JSON payload.
    $maxJsonForHtmlBytes = 33554432
    if ($reportBytes -gt $maxJsonForHtmlBytes) {
        throw "报告 JSON 体积超出单文件离线 HTML 安全上限 (32 MiB)，已中止嵌入以防内存溢出"
    }
    $templateHtml = [System.IO.File]::ReadAllText((Join-Path $TemplateDir 'template.html'), $utf8NoBom)
    $styleCss     = [System.IO.File]::ReadAllText((Join-Path $TemplateDir 'style.css'), $utf8NoBom)
    $appJs        = [System.IO.File]::ReadAllText((Join-Path $TemplateDir 'app.js'), $utf8NoBom)
    $reportB64    = [Convert]::ToBase64String($utf8NoBom.GetBytes($ReportJson))

    $html = $templateHtml.Replace('/*__WINDISKLENS_CSS__*/', $styleCss)
    $html = $html.Replace('/*__WINDISKLENS_JS__*/', $appJs)
    $html = $html.Replace('__WINDISKLENS_REPORT_B64__', $reportB64)

    $htmlBytes = $utf8NoBom.GetByteCount($html)
    if (($totalWritten + $htmlBytes) -gt $MaxOutputBudgetBytes) {
        throw "离线报告体积超出 256 MiB 预算上限，已中止发布"
    }
    Assert-WinDiskLensOutputSpace -DriveLetter $outLetter -AdditionalBytes $htmlBytes

    $htmlTmp = Join-Path $runDir 'index.html.tmp'
    $htmlFinal = Join-Path $runDir 'index.html'
    [System.IO.File]::WriteAllText($htmlTmp, $html, $utf8NoBom)
    Move-Item -LiteralPath $htmlTmp -Destination $htmlFinal -Force

    # 4. Publish manifest.json strictly last.
    $manifestObj = [ordered]@{
        schemaVersion = '1.0.0'
        runId         = $RunId
        engineVersion = $ManifestMeta.engineVersion
        ruleVersion   = $ManifestMeta.ruleVersion
        mode          = $ManifestMeta.mode
        status        = $ManifestMeta.status
        exitCode      = $ManifestMeta.exitCode
        startedAtUtc  = $ManifestMeta.startedAtUtc
        finishedAtUtc = $ManifestMeta.finishedAtUtc
        artifacts     = [ordered]@{
            reportHtml = 'index.html'
            reportJson = 'report.json'
            issuesLog  = 'issues.jsonl'
        }
        complete      = $true
    }
    $manifestTmp = Join-Path $runDir 'manifest.json.tmp'
    $manifestFinal = Join-Path $runDir 'manifest.json'
    [System.IO.File]::WriteAllText($manifestTmp, ($manifestObj | ConvertTo-Json -Depth 6), $utf8NoBom)
    Move-Item -LiteralPath $manifestTmp -Destination $manifestFinal -Force

    return [PSCustomObject]@{
        RunDirectory = $runDir
        ReportHtml   = $htmlFinal
        ReportJson   = $reportFinal
        IssuesLog    = $issuesFinal
        ManifestJson = $manifestFinal
    }
}
