using System;
using System.Collections.Generic;
using System.Threading;

namespace WinDiskLens.Core
{
    public enum RunStatus
    {
        Completed = 0,
        Partial = 2,
        Cancelled = 3,
        PreflightFailed = 4,
        Failed = 5
    }

    public enum SourceStatus
    {
        Ok,
        Partial,
        Denied,
        Unavailable,
        NotRequested
    }

    public enum RiskLevel
    {
        Low = 0,
        Medium = 1,
        High = 2,
        Protected = 3,
        Unknown = 4
    }

    public enum ResidualStatus
    {
        ActiveOrReferenced,
        Insufficient,
        High,
        Medium,
        Low,
        None
    }

    public interface IClock
    {
        DateTime UtcNow { get; }
        TimeSpan LocalOffset { get; }
    }

    public sealed class SystemClock : IClock
    {
        public DateTime UtcNow
        {
            get { return DateTime.UtcNow; }
        }

        public TimeSpan LocalOffset
        {
            get { return TimeZoneInfo.Local.GetUtcOffset(DateTime.Now); }
        }
    }

    public sealed class FixedClock : IClock
    {
        private readonly DateTime _utcNow;
        private readonly TimeSpan _offset;

        public FixedClock(DateTime utcNow, TimeSpan offset)
        {
            _utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
            _offset = offset;
        }

        public DateTime UtcNow { get { return _utcNow; } }
        public TimeSpan LocalOffset { get { return _offset; } }
    }

    public sealed class VolumeSnapshot
    {
        public string TimestampUtc { get; set; }
        public string Source { get; set; }
        public string VolumeSerial { get; set; }
        public string FileSystem { get; set; }
        public long? CapacityBytes { get; set; }
        public long? FreeBytes { get; set; }
        public long? AvailableBytes { get; set; }
        public bool QuotaLimited { get; set; }
        public List<string> Warnings { get; set; }

        public VolumeSnapshot()
        {
            Warnings = new List<string>();
        }
    }

    public sealed class EnumeratedEntry
    {
        public string DisplayPath { get; set; }
        public string InternalPath { get; set; }
        public string ParentPath { get; set; }
        public string Name { get; set; }
        public bool IsDirectory { get; set; }
        public uint Attributes { get; set; }
        public uint ReparseTag { get; set; }
        public long? LogicalBytesHint { get; set; }
        public string CreatedUtc { get; set; }
        public string ModifiedUtc { get; set; }
    }

    public sealed class FileMetadataResult
    {
        public bool Success { get; set; }
        public string VolumeSerial { get; set; }
        public string FileId { get; set; }
        public int LinkCount { get; set; }
        public long? LogicalBytes { get; set; }
        public long? AllocatedBytes { get; set; }
        public string AllocationSource { get; set; }
        public bool IsSparse { get; set; }
        public bool IsCompressed { get; set; }
        public bool IsCloudPlaceholder { get; set; }
        public string ErrorReason { get; set; }
        public int? Win32ErrorCode { get; set; }
    }

    public sealed class IssueRecord
    {
        public string Stage { get; set; }
        public string Reason { get; set; }
        public int? ErrorCode { get; set; }
        public string Path { get; set; }
        public string Message { get; set; }
    }

    public sealed class ScanProgress
    {
        public string Stage { get; set; }
        public long FilesScanned { get; set; }
        public long DirectoriesScanned { get; set; }
        public long SkippedCount { get; set; }
        public double ElapsedSeconds { get; set; }
    }

    public interface IVolumeProbe
    {
        VolumeSnapshot Capture(string driveRoot);
    }

    public interface IFileEnumerator
    {
        IEnumerable<EnumeratedEntry> EnumerateDirectory(string directoryDisplayPath, string directoryInternalPath, out IssueRecord error);
    }

    public interface IStreamingFileEnumerator : IFileEnumerator
    {
        IssueRecord EnumerateDirectoryStreaming(string directoryDisplayPath, string directoryInternalPath, Func<EnumeratedEntry, bool> onEntry);
    }

    public sealed class IssueSample
    {
        public string Path { get; set; }
        public string Message { get; set; }
    }

    public sealed class IssueGroupSummary
    {
        public string Stage { get; set; }
        public string Reason { get; set; }
        public int? ErrorCode { get; set; }
        public long Count { get; set; }
        public bool Truncated { get; set; }
        public List<IssueSample> Samples { get; set; }

        public IssueGroupSummary()
        {
            Samples = new List<IssueSample>();
        }
    }

    public interface IFileMetadata
    {
        FileMetadataResult Query(EnumeratedEntry entry);
    }

    public sealed class InventoryItem
    {
        public string ProductKey { get; set; }
        public string DisplayName { get; set; }
        public string Version { get; set; }
        public string Publisher { get; set; }
        public string InstallLocation { get; set; }
        public string UserScope { get; set; }
        public string Source { get; set; }
        public string PackageFamilyName { get; set; }
        public string ProductCode { get; set; }
    }

    public sealed class ActivityReference
    {
        public string Kind { get; set; }
        public string TargetPath { get; set; }
        public string ProductKey { get; set; }
        public string Name { get; set; }
    }

    public sealed class UninstallEventRecord
    {
        public string ProductKey { get; set; }
        public string ProductName { get; set; }
        public string Version { get; set; }
        public string TimestampUtc { get; set; }
        public bool Succeeded { get; set; }
        public string Source { get; set; }
    }

    public sealed class CoverageSourceStatus
    {
        public string Name { get; set; }
        public SourceStatus Status { get; set; }
        public string Scope { get; set; }
        public string Detail { get; set; }
    }

    public sealed class InventoryBundle
    {
        public List<InventoryItem> InstalledItems { get; set; }
        public List<ActivityReference> Activities { get; set; }
        public List<UninstallEventRecord> UninstallEvents { get; set; }
        public List<CoverageSourceStatus> SourceStatuses { get; set; }
        public Dictionary<string, string> KnownFolders { get; set; }

        public InventoryBundle()
        {
            InstalledItems = new List<InventoryItem>();
            Activities = new List<ActivityReference>();
            UninstallEvents = new List<UninstallEventRecord>();
            SourceStatuses = new List<CoverageSourceStatus>();
            KnownFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public interface IInventorySource
    {
        InventoryBundle Collect();
    }

    public interface IReportWriter
    {
        void WriteOutputs(string runDirectory, string reportJson, List<IssueRecord> issues, string manifestJson);
    }

    public sealed class LedgerObject
    {
        public string ObjectKey { get; set; }
        public string VolumeSerial { get; set; }
        public string FileId { get; set; }
        public long AllocatedBytes { get; set; }
        public long? LogicalBytes { get; set; }
        public string AllocationSource { get; set; }
        public int LinkCount { get; set; }
        public List<string> ObservedPaths { get; set; }
        public string PrimaryPath { get; set; }
        public string PrimaryDirectoryPath { get; set; }
        public string Name { get; set; }
        public string Extension { get; set; }
        public string ModifiedUtc { get; set; }
        public bool IsShared { get; set; }
        public bool UncoveredLinks { get; set; }
        public bool IsSparse { get; set; }
        public bool IsCompressed { get; set; }
        public bool IsCloud { get; set; }
        public string CategoryCode { get; set; }
        public string ProductKey { get; set; }
        public string ProductName { get; set; }
        public RiskLevel Risk { get; set; }
        public HashSet<string> Tags { get; set; }
        public List<string> EvidenceIds { get; set; }
        public bool HasAttributionConflict { get; set; }

        public LedgerObject()
        {
            ObservedPaths = new List<string>();
            Tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            EvidenceIds = new List<string>();
            CategoryCode = "12";
            Risk = RiskLevel.Unknown;
        }
    }

    public sealed class DirectoryNode
    {
        public string Id { get; set; }
        public string ParentId { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public int Depth { get; set; }
        public bool IsVirtualShared { get; set; }
        public long ExclusiveBytes { get; set; }
        public long SharedRefBytes { get; set; }
        public int FileCount { get; set; }
        public int ErrorCount { get; set; }
        public string CoverageStatus { get; set; }
        public List<LedgerObject> TopFiles { get; set; }

        public DirectoryNode()
        {
            CoverageStatus = "complete";
            TopFiles = new List<LedgerObject>();
        }
    }

    public sealed class ScanBudget
    {
        public int WorkerCount { get; set; }
        public long MaxWorkingSetBytes { get; set; }
        public long MaxIssuesSampled { get; set; }
        public int TopAllocatedLimit { get; set; }
        public int TopLogicalLimit { get; set; }
        public int PerDirectoryTopLimit { get; set; }
        public int TopDirectoriesLimit { get; set; }
        public long? MaxObjectsForTesting { get; set; }

        public ScanBudget()
        {
            WorkerCount = 2;
            MaxWorkingSetBytes = 512L * 1024L * 1024L;
            MaxIssuesSampled = 2000;
            TopAllocatedLimit = 100;
            TopLogicalLimit = 100;
            PerDirectoryTopLimit = 20;
            TopDirectoriesLimit = 100;
        }
    }
}
