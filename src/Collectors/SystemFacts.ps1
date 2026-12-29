Set-StrictMode -Version Latest

function Get-WinDiskLensSystemFacts {
    param(
        [Parameter(Mandatory = $true)]
        [object]$Reconciliation,
        [Parameter(Mandatory = $true)]
        [array]$Categories,
        [Parameter(Mandatory = $false)]
        [array]$Directories = @(),
        [bool]$IsElevated = $false
    )

    $utcNow = [DateTime]::UtcNow.ToString('o')
    $facts = New-Object System.Collections.Generic.List[object]

    $catMap = @{}
    foreach ($c in $Categories) {
        $catMap[$c.code] = $c.allocatedBytes
    }

    # Measure actual C:\Windows\WinSxS subtree rather than misreporting all of Category 01.
    $winSxSBytes = $null
    $winSxSStatus = 'unavailable'
    foreach ($d in $Directories) {
        if ($d.path -ieq 'C:\Windows\WinSxS') {
            $winSxSBytes = [string]$d.exclusiveBytes
            $winSxSStatus = 'ok'
            break
        }
    }

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_winsxs'
        name                 = 'WinSxS 组件存储（独占子树，不含共享硬链接重复计入）'
        source               = 'mainLedger+WinSxSDir'
        timestampUtc         = $utcNow
        status               = $winSxSStatus
        bytes                = $winSxSBytes
        includedInMainLedger = $true
        note                 = '仅展示 C:\Windows\WinSxS 独占子树实测值；与 System32 共享的硬链接已归入虚拟“共享对象”节点，严禁手动删除目录。P1 可选启用 DISM 组件分析。'
        manualPath           = '设置 -> 系统 -> 存储 -> 临时文件 / Windows 更新清理'
    })

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_special_files'
        name                 = '休眠、分页与交换文件 (hiberfil / pagefile / swapfile)'
        source               = 'mainLedger'
        timestampUtc         = $utcNow
        status               = 'ok'
        bytes                = $catMap['02']
        includedInMainLedger = $true
        note                 = '仅展示本次有权读取到的系统根特殊文件，关联快速启动与虚拟内存，不倡导一律关闭。'
        manualPath           = '控制面板 -> 系统 -> 高级系统设置 -> 性能设置 / 电源选项'
    })

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_windows_old'
        name                 = '旧系统备份与恢复区 (Windows.old 等)'
        source               = 'mainLedger'
        timestampUtc         = $utcNow
        status               = 'ok'
        bytes                = $catMap['03']
        includedInMainLedger = $true
        note                 = '删除旧系统文件后将无法回退至上一版本 Windows。'
        manualPath           = '设置 -> 系统 -> 存储 -> 临时文件 -> 以前的 Windows 安装'
    })

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_vss_restore'
        name                 = '系统还原点与卷影副本 (VSS)'
        source               = 'systemPolicyP0'
        timestampUtc         = $utcNow
        status               = if ($IsElevated) { 'notRequested' } else { 'denied' }
        bytes                = $null
        includedInMainLedger = $false
        note                 = 'P0 不主动调用 vssadmin，也不将所有未解释卷差额归因于还原点。请在系统保护界面人工核查。'
        manualPath           = '控制面板 -> 系统 -> 系统保护 -> 配置'
    })

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_reserved_storage'
        name                 = 'Windows 保留存储 (Reserved Storage)'
        source               = 'systemPolicyP0'
        timestampUtc         = $utcNow
        status               = 'notRequested'
        bytes                = $null
        includedInMainLedger = $false
        note                 = '保留存储用于确保 Windows 更新顺畅，其状态不可直接换算为可安全回收字节数。'
        manualPath           = '设置 -> 系统 -> 存储 -> 显示更多类别 -> 系统和保留空间'
    })

    $facts.Add([PSCustomObject]@{
        id                   = 'sf_recycle_bin'
        name                 = '当前卷回收站 ($Recycle.Bin)'
        source               = 'mainLedger'
        timestampUtc         = $utcNow
        status               = if ($IsElevated) { 'ok' } else { 'partial' }
        bytes                = $catMap['11']
        includedInMainLedger = $true
        note                 = '仅计入当前权限可访问的回收站条目；清空回收站将失去原位置恢复入口。'
        manualPath           = '桌面 -> 回收站（或设置 -> 系统 -> 存储 -> 临时文件）'
    })

    return $facts.ToArray()
}
