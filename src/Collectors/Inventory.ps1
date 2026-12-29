Set-StrictMode -Version Latest

function Get-WinDiskLensKnownFolders {
    param(
        [string]$DriveRoot = 'C:\'
    )

    $map = @{
        SystemDrive     = $DriveRoot.TrimEnd('\') + '\'
        Windows         = $env:SystemRoot
        ProgramFiles    = $env:ProgramFiles
        ProgramFilesX86 = ${env:ProgramFiles(x86)}
        ProgramData     = $env:ProgramData
        LocalAppData    = $env:LOCALAPPDATA
        LocalLowAppData = if ($env:USERPROFILE) { Join-Path $env:USERPROFILE 'AppData\LocalLow' } else { $null }
        RoamingAppData  = $env:APPDATA
        UserProfile     = $env:USERPROFILE
        Temp            = $env:TEMP
        RecycleBin      = (Join-Path ($DriveRoot.TrimEnd('\') + '\') '$Recycle.Bin')
    }

    try {
        $map['KnownDocuments'] = [Environment]::GetFolderPath('MyDocuments')
        $map['KnownDesktop']   = [Environment]::GetFolderPath('Desktop')
        $map['KnownPictures']  = [Environment]::GetFolderPath('MyPictures')
        $map['KnownVideos']    = [Environment]::GetFolderPath('MyVideos')
        $downloads = (New-Object -ComObject Shell.Application).NameSpace('shell:Downloads')
        if ($null -ne $downloads -and $null -ne $downloads.Self) {
            $map['KnownDownloads'] = [string]$downloads.Self.Path
        } elseif ($env:USERPROFILE) {
            $map['KnownDownloads'] = Join-Path $env:USERPROFILE 'Downloads'
        }
    } catch {
        if ($env:USERPROFILE -and -not $map.ContainsKey('KnownDownloads')) {
            $map['KnownDownloads'] = Join-Path $env:USERPROFILE 'Downloads'
        }
    }

    return $map
}

function Resolve-ExecutablePathOnly {
    param([string]$RawCommand)
    if ([string]::IsNullOrWhiteSpace($RawCommand)) { return '' }
    $trimmed = $RawCommand.Trim()
    if ($trimmed.StartsWith('"')) {
        $end = $trimmed.IndexOf('"', 1)
        if ($end -gt 1) { return $trimmed.Substring(1, $end - 1) }
    }
    if ($trimmed -match '^([A-Za-z]:\\[^"\r\n]+?\.(?:exe|dll|cmd|bat|ps1))(?:\s|$)') {
        return $Matches[1]
    }
    $first = ($trimmed -split '\s+')[0]
    return $first
}

function Get-WinDiskLensSoftwareInventory {
    param(
        [bool]$IsElevated = $false
    )

    $installed = New-Object System.Collections.Generic.List[object]
    $activities = New-Object System.Collections.Generic.List[object]
    $uninstallEvents = New-Object System.Collections.Generic.List[object]
    $statuses = New-Object System.Collections.Generic.List[object]

    # 1. Read 64-bit and 32-bit Uninstall registry hives directly (avoid MSI consistency-check WMI queries).
    $regPaths = @(
        @{ Path = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'; Scope = 'machine64' },
        @{ Path = 'HKLM:\Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'; Scope = 'machine32' },
        @{ Path = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'; Scope = 'currentUser' }
    )

    $regErrors = 0
    foreach ($entry in $regPaths) {
        try {
            $items = Get-ItemProperty -Path $entry.Path -ErrorAction SilentlyContinue
            foreach ($item in $items) {
                $nameProp = $item.PSObject.Properties['DisplayName']
                $name = if ($null -ne $nameProp) { [string]$nameProp.Value } else { '' }
                if ([string]::IsNullOrWhiteSpace($name)) { continue }

                $verProp = $item.PSObject.Properties['DisplayVersion']
                $pubProp = $item.PSObject.Properties['Publisher']
                $locProp = $item.PSObject.Properties['InstallLocation']
                $childProp = $item.PSObject.Properties['PSChildName']

                $installLoc = if ($null -ne $locProp) { [string]$locProp.Value } else { '' }
                if ($installLoc -match '^[A-Za-z]:\\?$' -or $installLoc -match '^[A-Za-z]:\\Windows\\?$') {
                    $installLoc = ''
                }
                $installed.Add([PSCustomObject]@{
                    productKey        = ($name.ToLowerInvariant() -replace '[^a-z0-9]+', '.').Trim('.')
                    displayName       = $name
                    version           = if ($null -ne $verProp) { [string]$verProp.Value } else { '' }
                    publisher         = if ($null -ne $pubProp) { [string]$pubProp.Value } else { '' }
                    installLocation   = $installLoc
                    userScope         = $entry.Scope
                    source            = 'uninstallRegistry'
                    packageFamilyName = $null
                    productCode       = if ($null -ne $childProp) { [string]$childProp.Value } else { '' }
                })
            }
        } catch {
            $regErrors++
        }
    }

    $statuses.Add([PSCustomObject]@{
        name   = 'uninstallRegistry'
        status = if ($regErrors -eq 0) { if ($IsElevated) { 'ok' } else { 'partial' } } else { 'partial' }
        scope  = if ($IsElevated) { 'machine+currentUser' } else { 'machine+currentUser (other users unavailable)' }
        detail = '仅读取本机及当前用户 Uninstall 注册表视图，不加载离线配置单元'
    })

    # 2. Appx packages (current user; all users only when elevated).
    try {
        $appx = if ($IsElevated) {
            Get-AppxPackage -AllUsers -ErrorAction Stop
        } else {
            Get-AppxPackage -ErrorAction Stop
        }
        foreach ($pkg in $appx) {
            $installed.Add([PSCustomObject]@{
                productKey        = [string]$pkg.PackageFamilyName
                displayName       = [string]$pkg.Name
                version           = [string]$pkg.Version
                publisher         = [string]$pkg.Publisher
                installLocation   = [string]$pkg.InstallLocation
                userScope         = if ($IsElevated) { 'allUsers' } else { 'currentUser' }
                source            = 'appx'
                packageFamilyName = [string]$pkg.PackageFamilyName
                productCode       = $null
            })
        }
        $statuses.Add([PSCustomObject]@{
            name   = 'appxPackages'
            status = if ($IsElevated) { 'ok' } else { 'partial' }
            scope  = if ($IsElevated) { 'allUsers' } else { 'currentUser' }
            detail = '商店应用清单（仅元数据）'
        })
    } catch {
        $statuses.Add([PSCustomObject]@{
            name   = 'appxPackages'
            status = 'unavailable'
            scope  = 'currentUser'
            detail = '无法查询 Appx 商店应用清单'
        })
    }

    # 3. Active references: process image paths, services, startup Run entries, scheduled tasks (executable path ONLY, never full arguments).
    $seenActivityPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $actDegraded = -not $IsElevated

    try {
        foreach ($p in (Get-Process -ErrorAction SilentlyContinue)) {
            try {
                $exe = $p.Path
                if (-not [string]::IsNullOrWhiteSpace($exe) -and $seenActivityPaths.Add("proc:$exe")) {
                    $activities.Add([PSCustomObject]@{ kind = 'process'; targetPath = $exe; productKey = $null; name = [string]$p.ProcessName })
                }
            } catch {
                $actDegraded = $true
            }
        }
    } catch { $actDegraded = $true }

    try {
        foreach ($svc in (Get-CimInstance -ClassName Win32_Service -ErrorAction SilentlyContinue)) {
            $exe = Resolve-ExecutablePathOnly ([string]$svc.PathName)
            if (-not [string]::IsNullOrWhiteSpace($exe) -and $seenActivityPaths.Add("svc:$exe")) {
                $activities.Add([PSCustomObject]@{ kind = 'service'; targetPath = $exe; productKey = $null; name = [string]$svc.Name })
            }
        }
    } catch { $actDegraded = $true }

    $runKeys = @(
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run',
        'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    )
    foreach ($rk in $runKeys) {
        try {
            if (Test-Path -LiteralPath $rk) {
                $props = Get-ItemProperty -LiteralPath $rk -ErrorAction SilentlyContinue
                foreach ($prop in $props.PSObject.Properties) {
                    if ($prop.Name -like 'PS*') { continue }
                    $exe = Resolve-ExecutablePathOnly ([string]$prop.Value)
                    if (-not [string]::IsNullOrWhiteSpace($exe) -and $seenActivityPaths.Add("run:$exe")) {
                        $activities.Add([PSCustomObject]@{ kind = 'startup'; targetPath = $exe; productKey = $null; name = [string]$prop.Name })
                    }
                }
            }
        } catch { $actDegraded = $true }
    }

    try {
        foreach ($task in (Get-ScheduledTask -ErrorAction SilentlyContinue)) {
            foreach ($act in $task.Actions) {
                $execProp = $act.PSObject.Properties['Execute']
                if ($null -ne $execProp -and -not [string]::IsNullOrWhiteSpace([string]$execProp.Value)) {
                    $exe = Resolve-ExecutablePathOnly ([string]$execProp.Value)
                    if (-not [string]::IsNullOrWhiteSpace($exe) -and $seenActivityPaths.Add("task:$exe")) {
                        $activities.Add([PSCustomObject]@{ kind = 'scheduledTask'; targetPath = $exe; productKey = $null; name = [string]$task.TaskName })
                    }
                }
            }
        }
    } catch { $actDegraded = $true }

    $statuses.Add([PSCustomObject]@{
        name   = 'activities'
        status = if ($actDegraded) { 'partial' } else { 'ok' }
        scope  = if ($IsElevated) { 'processes+services+startup+tasks' } else { 'currentUserAccessible+services+startup+tasks' }
        detail = '仅采集进程、服务、启动项与计划任务的目标可执行路径，不导出命令行参数'
    })

    # 4. Read-only MSI uninstall events from Application log (best-effort; missing events never assert non-uninstall).
    try {
        $evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; Id = @(1034, 11724) } -MaxEvents 100 -ErrorAction Stop
        foreach ($ev in $evts) {
            $msg = [string]$ev.Message
            if ($msg -match 'Product:\s*([^-\r\n]+?)\s*--') {
                $pName = $Matches[1].Trim()
                $uninstallEvents.Add([PSCustomObject]@{
                    productKey   = ($pName.ToLowerInvariant() -replace '[^a-z0-9]+', '.').Trim('.')
                    productName  = $pName
                    version      = ''
                    timestampUtc = $ev.TimeCreated.ToUniversalTime().ToString('o')
                    succeeded    = $true
                    source       = 'MsiInstallerEventLog'
                })
            }
        }
        $statuses.Add([PSCustomObject]@{
            name   = 'uninstallEvents'
            status = 'ok'
            scope  = 'Application/MsiInstaller (latest 100)'
            detail = '仅覆盖 MSI 卸载事件，非 MSI 软件无记录属正常情况'
        })
    } catch {
        $statuses.Add([PSCustomObject]@{
            name   = 'uninstallEvents'
            status = 'unavailable'
            scope  = 'Application/MsiInstaller'
            detail = '未查询到或无权读取 MSI 卸载事件日志'
        })
    }

    return [PSCustomObject]@{
        installedItems  = $installed.ToArray()
        activities      = $activities.ToArray()
        uninstallEvents = $uninstallEvents.ToArray()
        sourceStatuses  = $statuses.ToArray()
        knownFolders    = Get-WinDiskLensKnownFolders
    }
}
