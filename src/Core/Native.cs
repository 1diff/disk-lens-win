using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinDiskLens.Core
{
    internal static class NativeMethods
    {
        public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        public const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200;
        public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        public const uint FILE_ATTRIBUTE_COMPRESSED = 0x00000800;
        public const uint FILE_ATTRIBUTE_OFFLINE = 0x00001000;
        public const uint FILE_ATTRIBUTE_UNPINNED = 0x00100000;
        public const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000;
        public const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;

        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint FILE_SHARE_DELETE = 0x00000004;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

        public const int FIND_FIRST_EX_LARGE_FETCH = 2;
        public const int ERROR_NO_MORE_FILES = 18;
        public const int ERROR_ACCESS_DENIED = 5;
        public const int ERROR_FILE_NOT_FOUND = 2;
        public const int ERROR_PATH_NOT_FOUND = 3;
        public const int ERROR_SHARING_VIOLATION = 32;
        public const uint INVALID_FILE_SIZE = 0xFFFFFFFF;

        public enum FINDEX_INFO_LEVELS
        {
            FindExInfoStandard = 0,
            FindExInfoBasic = 1
        }

        public enum FINDEX_SEARCH_OPS
        {
            FindExSearchNameMatch = 0
        }

        public enum FILE_INFO_BY_HANDLE_CLASS
        {
            FileStandardInfo = 1,
            FileIdInfo = 18
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;

            public DateTime ToUtcDateTime()
            {
                long ticks = ((long)dwHighDateTime << 32) | dwLowDateTime;
                if (ticks <= 0)
                {
                    return DateTime.MinValue;
                }
                return DateTime.FromFileTimeUtc(ticks);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_STANDARD_INFO
        {
            public long AllocationSize;
            public long EndOfFile;
            public uint NumberOfLinks;
            [MarshalAs(UnmanagedType.U1)]
            public bool DeletePending;
            [MarshalAs(UnmanagedType.U1)]
            public bool Directory;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_ID_128
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] Identifier;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_ID_INFO
        {
            public ulong VolumeSerialNumber;
            public FILE_ID_128 FileId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr FindFirstFileExW(
            string lpFileName,
            FINDEX_INFO_LEVELS fInfoLevelId,
            out WIN32_FIND_DATAW lpFindFileData,
            FINDEX_SEARCH_OPS fSearchOp,
            IntPtr lpSearchFilter,
            int dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandleEx(
            SafeFileHandle hFile,
            FILE_INFO_BY_HANDLE_CLASS FileInformationClass,
            IntPtr lpFileInformation,
            uint dwBufferSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetDiskFreeSpaceExW(
            string lpDirectoryName,
            out ulong lpFreeBytesAvailableToCaller,
            out ulong lpTotalNumberOfBytes,
            out ulong lpTotalNumberOfFreeBytes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformationW(
            string lpRootPathName,
            StringBuilder lpVolumeNameBuffer,
            int nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            StringBuilder lpFileSystemNameBuffer,
            int nFileSystemNameSize);

        public static string ToExtendedPath(string displayPath)
        {
            if (string.IsNullOrEmpty(displayPath))
            {
                return displayPath;
            }
            if (displayPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return displayPath;
            }
            return @"\\?\" + displayPath;
        }

        public static bool IsCloudPlaceholder(uint attributes)
        {
            const uint cloudMask = FILE_ATTRIBUTE_OFFLINE |
                                   FILE_ATTRIBUTE_RECALL_ON_OPEN |
                                   FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
                                   FILE_ATTRIBUTE_UNPINNED;
            return (attributes & cloudMask) != 0;
        }

        public static bool IsReparsePoint(uint attributes)
        {
            return (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        }

        // Unified 64-bit FILE_ID_INFO.VolumeSerialNumber for both directories (scan root / output dir) and files.
        public static string QueryVolumeSerial64(string displayPath, out int win32Error)
        {
            win32Error = 0;
            string extPath = ToExtendedPath(displayPath);
            using (SafeFileHandle handle = CreateFileW(
                extPath,
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero))
            {
                if (handle == null || handle.IsInvalid)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return null;
                }

                int idSize = Marshal.SizeOf(typeof(FILE_ID_INFO));
                IntPtr idBuf = Marshal.AllocHGlobal(idSize);
                try
                {
                    if (!GetFileInformationByHandleEx(
                        handle,
                        FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
                        idBuf,
                        (uint)idSize))
                    {
                        win32Error = Marshal.GetLastWin32Error();
                        return null;
                    }

                    FILE_ID_INFO idInfo = (FILE_ID_INFO)Marshal.PtrToStructure(idBuf, typeof(FILE_ID_INFO));
                    return idInfo.VolumeSerialNumber.ToString("X16");
                }
                finally
                {
                    Marshal.FreeHGlobal(idBuf);
                }
            }
        }
    }

    public sealed class WindowsVolumeProbe : IVolumeProbe
    {
        private readonly IClock _clock;

        public WindowsVolumeProbe(IClock clock)
        {
            _clock = clock;
        }

        public string GetPathVolumeSerial64(string path)
        {
            int err;
            return NativeMethods.QueryVolumeSerial64(path, out err);
        }

        public VolumeSnapshot Capture(string driveRoot)
        {
            VolumeSnapshot snap = new VolumeSnapshot();
            snap.TimestampUtc = _clock.UtcNow.ToString("o");
            snap.Source = "GetDiskFreeSpaceExW+FileIdInfo";

            string root = driveRoot.EndsWith(@"\", StringComparison.Ordinal) ? driveRoot : driveRoot + @"\";
            ulong avail;
            ulong total;
            ulong free;
            if (NativeMethods.GetDiskFreeSpaceExW(root, out avail, out total, out free))
            {
                snap.CapacityBytes = checked((long)total);
                snap.FreeBytes = checked((long)free);
                snap.AvailableBytes = checked((long)avail);
                if (avail != free)
                {
                    snap.QuotaLimited = true;
                    snap.Warnings.Add("callerAvailableDiffersFromTotalFree");
                }
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                snap.Warnings.Add("GetDiskFreeSpaceExW_failed_" + err.ToString());
            }

            // Use FILE_ID_INFO on the root directory so VolumeSerial matches per-file FILE_ID_INFO 1:1 (16-hex).
            int idErr;
            string serial64 = NativeMethods.QueryVolumeSerial64(root, out idErr);
            if (!string.IsNullOrEmpty(serial64))
            {
                snap.VolumeSerial = serial64;
            }
            else
            {
                snap.Warnings.Add("RootFileIdInfo_failed_" + idErr.ToString());
            }

            StringBuilder volName = new StringBuilder(261);
            StringBuilder fsName = new StringBuilder(261);
            uint serial32;
            uint maxComp;
            uint flags;
            if (NativeMethods.GetVolumeInformationW(root, volName, volName.Capacity, out serial32, out maxComp, out flags, fsName, fsName.Capacity))
            {
                snap.FileSystem = fsName.ToString();
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                snap.Warnings.Add("GetVolumeInformationW_failed_" + err.ToString());
            }

            return snap;
        }
    }

    public sealed class WindowsFileEnumerator : IStreamingFileEnumerator
    {
        public IEnumerable<EnumeratedEntry> EnumerateDirectory(string directoryDisplayPath, string directoryInternalPath, out IssueRecord error)
        {
            List<EnumeratedEntry> results = new List<EnumeratedEntry>();
            error = EnumerateDirectoryStreaming(directoryDisplayPath, directoryInternalPath, delegate(EnumeratedEntry entry)
            {
                results.Add(entry);
                return true;
            });
            return results;
        }

        public IssueRecord EnumerateDirectoryStreaming(string directoryDisplayPath, string directoryInternalPath, Func<EnumeratedEntry, bool> onEntry)
        {
            IssueRecord error = null;
            string cleanInternal = directoryInternalPath.EndsWith(@"\", StringComparison.Ordinal)
                ? directoryInternalPath + "*"
                : directoryInternalPath + @"\*";

            NativeMethods.WIN32_FIND_DATAW findData;
            IntPtr handle = NativeMethods.FindFirstFileExW(
                cleanInternal,
                NativeMethods.FINDEX_INFO_LEVELS.FindExInfoBasic,
                out findData,
                NativeMethods.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
                IntPtr.Zero,
                NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != NativeMethods.ERROR_FILE_NOT_FOUND && err != NativeMethods.ERROR_NO_MORE_FILES)
                {
                    error = new IssueRecord
                    {
                        Stage = "enumerate",
                        Reason = MapWin32Reason(err),
                        ErrorCode = err,
                        Path = directoryDisplayPath,
                        Message = "枚举目录失败 (Win32=" + err.ToString() + ")"
                    };
                }
                return error;
            }

            bool stoppedEarly = false;
            try
            {
                do
                {
                    string name = findData.cFileName;
                    if (name == "." || name == "..")
                    {
                        continue;
                    }

                    string childDisplay = directoryDisplayPath.EndsWith(@"\", StringComparison.Ordinal)
                        ? directoryDisplayPath + name
                        : directoryDisplayPath + @"\" + name;
                    string childInternal = directoryInternalPath.EndsWith(@"\", StringComparison.Ordinal)
                        ? directoryInternalPath + name
                        : directoryInternalPath + @"\" + name;

                    long logicalHint = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                    DateTime created = findData.ftCreationTime.ToUtcDateTime();
                    DateTime modified = findData.ftLastWriteTime.ToUtcDateTime();

                    EnumeratedEntry entry = new EnumeratedEntry
                    {
                        DisplayPath = childDisplay,
                        InternalPath = childInternal,
                        ParentPath = directoryDisplayPath,
                        Name = name,
                        IsDirectory = (findData.dwFileAttributes & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0,
                        Attributes = findData.dwFileAttributes,
                        ReparseTag = findData.dwReserved0,
                        LogicalBytesHint = logicalHint,
                        CreatedUtc = created == DateTime.MinValue ? null : created.ToString("o"),
                        ModifiedUtc = modified == DateTime.MinValue ? null : modified.ToString("o")
                    };

                    if (onEntry != null && !onEntry(entry))
                    {
                        stoppedEarly = true;
                        break;
                    }
                }
                while (NativeMethods.FindNextFileW(handle, out findData));

                if (!stoppedEarly)
                {
                    int endErr = Marshal.GetLastWin32Error();
                    if (endErr != NativeMethods.ERROR_NO_MORE_FILES && endErr != 0)
                    {
                        error = new IssueRecord
                        {
                            Stage = "enumerate",
                            Reason = MapWin32Reason(endErr),
                            ErrorCode = endErr,
                            Path = directoryDisplayPath,
                            Message = "枚举中断 (Win32=" + endErr.ToString() + ")"
                        };
                    }
                }
            }
            finally
            {
                NativeMethods.FindClose(handle);
            }

            return error;
        }

        internal static string MapWin32Reason(int code)
        {
            if (code == NativeMethods.ERROR_ACCESS_DENIED) return "accessDenied";
            if (code == NativeMethods.ERROR_FILE_NOT_FOUND || code == NativeMethods.ERROR_PATH_NOT_FOUND) return "notFoundDuringScan";
            if (code == NativeMethods.ERROR_SHARING_VIOLATION) return "sharingViolation";
            return "win32Error";
        }
    }

    public sealed class WindowsFileMetadata : IFileMetadata
    {
        public FileMetadataResult Query(EnumeratedEntry entry)
        {
            FileMetadataResult res = new FileMetadataResult();
            res.LogicalBytes = entry.LogicalBytesHint;
            res.IsSparse = (entry.Attributes & NativeMethods.FILE_ATTRIBUTE_SPARSE_FILE) != 0;
            res.IsCompressed = (entry.Attributes & NativeMethods.FILE_ATTRIBUTE_COMPRESSED) != 0;
            res.IsCloudPlaceholder = NativeMethods.IsCloudPlaceholder(entry.Attributes);

            if (res.IsCloudPlaceholder || NativeMethods.IsReparsePoint(entry.Attributes))
            {
                res.Success = false;
                res.ErrorReason = res.IsCloudPlaceholder ? "cloudPlaceholderSkipped" : "reparsePointSkipped";
                return res;
            }

            // Metadata-only handle (dwDesiredAccess = 0) with FILE_FLAG_OPEN_REPARSE_POINT.
            uint flags = NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT;
            using (SafeFileHandle handle = NativeMethods.CreateFileW(
                entry.InternalPath,
                0,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                flags,
                IntPtr.Zero))
            {
                if (handle == null || handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    res.Success = false;
                    res.Win32ErrorCode = err;
                    res.ErrorReason = WindowsFileEnumerator.MapWin32Reason(err);
                    return res;
                }

                int stdSize = Marshal.SizeOf(typeof(NativeMethods.FILE_STANDARD_INFO));
                IntPtr stdBuf = Marshal.AllocHGlobal(stdSize);
                try
                {
                    if (!NativeMethods.GetFileInformationByHandleEx(
                        handle,
                        NativeMethods.FILE_INFO_BY_HANDLE_CLASS.FileStandardInfo,
                        stdBuf,
                        (uint)stdSize))
                    {
                        int err = Marshal.GetLastWin32Error();
                        res.Success = false;
                        res.Win32ErrorCode = err;
                        res.ErrorReason = "fileStandardInfoFailed";
                        return res;
                    }

                    NativeMethods.FILE_STANDARD_INFO stdInfo = (NativeMethods.FILE_STANDARD_INFO)Marshal.PtrToStructure(stdBuf, typeof(NativeMethods.FILE_STANDARD_INFO));
                    res.LogicalBytes = stdInfo.EndOfFile;
                    res.LinkCount = checked((int)stdInfo.NumberOfLinks);
                    res.AllocatedBytes = stdInfo.AllocationSize;
                    res.AllocationSource = "FileStandardInfo.AllocationSize";
                }
                finally
                {
                    Marshal.FreeHGlobal(stdBuf);
                }

                int idSize = Marshal.SizeOf(typeof(NativeMethods.FILE_ID_INFO));
                IntPtr idBuf = Marshal.AllocHGlobal(idSize);
                try
                {
                    if (!NativeMethods.GetFileInformationByHandleEx(
                        handle,
                        NativeMethods.FILE_INFO_BY_HANDLE_CLASS.FileIdInfo,
                        idBuf,
                        (uint)idSize))
                    {
                        int err = Marshal.GetLastWin32Error();
                        res.Success = false;
                        res.Win32ErrorCode = err;
                        res.ErrorReason = "fileIdInfoFailed";
                        return res;
                    }

                    NativeMethods.FILE_ID_INFO idInfo = (NativeMethods.FILE_ID_INFO)Marshal.PtrToStructure(idBuf, typeof(NativeMethods.FILE_ID_INFO));
                    res.VolumeSerial = idInfo.VolumeSerialNumber.ToString("X16");
                    res.FileId = BitConverter.ToString(idInfo.FileId.Identifier).Replace("-", string.Empty);
                }
                finally
                {
                    Marshal.FreeHGlobal(idBuf);
                }
            }

            if (res.IsSparse || res.IsCompressed)
            {
                uint high;
                uint low = NativeMethods.GetCompressedFileSizeW(entry.InternalPath, out high);
                int err = Marshal.GetLastWin32Error();
                if (low == NativeMethods.INVALID_FILE_SIZE && err != 0)
                {
                    res.AllocatedBytes = null;
                    res.AllocationSource = "unknown";
                    res.Success = false;
                    res.Win32ErrorCode = err;
                    res.ErrorReason = "compressedSizeQueryFailed";
                    return res;
                }
                res.AllocatedBytes = ((long)high << 32) | low;
                res.AllocationSource = "GetCompressedFileSizeW";
            }

            res.Success = true;
            return res;
        }
    }
}
