Set-StrictMode -Version Latest

function Get-WinDiskLensVolumeSnapshot {
    param(
        [Parameter(Mandatory = $true)]
        [string]$DriveLetter,
        [Parameter(Mandatory = $false)]
        [object]$NativeProbe
    )

    $normalized = $DriveLetter.TrimEnd('\', ':').ToUpperInvariant()
    $deviceId = "${normalized}:"
    $rootPath = "${normalized}:\"
    $utcNow = [DateTime]::UtcNow.ToString('o')
    $warnings = New-Object System.Collections.Generic.List[string]

    $cimCapacity = $null
    $cimFree = $null
    $cimFs = $null
    $cimSerial = $null
    $source = 'Win32_LogicalDisk'

    try {
        $disk = Get-CimInstance -ClassName Win32_LogicalDisk -Filter "DeviceID='$deviceId'" -ErrorAction Stop
        if ($null -ne $disk) {
            if ($null -ne $disk.Size) { $cimCapacity = [int64]$disk.Size }
            if ($null -ne $disk.FreeSpace) { $cimFree = [int64]$disk.FreeSpace }
            $cimFs = [string]$disk.FileSystem
            $cimSerial = [string]$disk.VolumeSerialNumber
        } else {
            $warnings.Add('Win32_LogicalDisk_empty')
        }
    } catch {
        $warnings.Add('Win32_LogicalDisk_query_failed')
    }

    $nativeSnap = $null
    if ($null -ne $NativeProbe) {
        try {
            $nativeSnap = $NativeProbe.Capture($rootPath)
        } catch {
            $warnings.Add('NativeVolumeProbe_failed')
        }
    }

    $capacity = $cimCapacity
    $free = $cimFree
    $available = $cimFree
    $quotaLimited = $false
    $fileSystem = $cimFs
    $serial = $cimSerial

    if ($null -ne $nativeSnap) {
        if ($null -eq $capacity -and $null -ne $nativeSnap.CapacityBytes) {
            $capacity = [int64]$nativeSnap.CapacityBytes
            $source = 'GetDiskFreeSpaceExW'
        }
        if ($null -eq $free -and $null -ne $nativeSnap.FreeBytes) {
            $free = [int64]$nativeSnap.FreeBytes
        }
        if ($null -ne $nativeSnap.AvailableBytes) {
            $available = [int64]$nativeSnap.AvailableBytes
        }
        if ($null -eq $fileSystem -and -not [string]::IsNullOrEmpty($nativeSnap.FileSystem)) {
            $fileSystem = $nativeSnap.FileSystem
        }
        if (-not [string]::IsNullOrEmpty($nativeSnap.VolumeSerial)) {
            $serial = $nativeSnap.VolumeSerial
        }
        if ($nativeSnap.QuotaLimited) {
            $quotaLimited = $true
        }
        if ($null -ne $cimCapacity -and $null -ne $nativeSnap.CapacityBytes -and $cimCapacity -ne [int64]$nativeSnap.CapacityBytes) {
            $warnings.Add('volume_capacity_source_mismatch')
        }
        foreach ($w in $nativeSnap.Warnings) {
            if (-not $warnings.Contains($w)) { $warnings.Add($w) }
        }
        if ($source -eq 'Win32_LogicalDisk') {
            $source = 'Win32_LogicalDisk+GetDiskFreeSpaceExW'
        }
    }

    if ($null -ne $free -and $null -ne $available -and $free -ne $available) {
        $quotaLimited = $true
    }

    return [PSCustomObject]@{
        timestampUtc   = $utcNow
        source         = $source
        volumeSerial   = $serial
        fileSystem     = $fileSystem
        capacityBytes  = if ($null -eq $capacity) { $null } else { $capacity.ToString() }
        freeBytes      = if ($null -eq $free) { $null } else { $free.ToString() }
        availableBytes = if ($null -eq $available) { $null } else { $available.ToString() }
        quotaLimited   = [bool]$quotaLimited
        warnings       = @($warnings)
    }
}
