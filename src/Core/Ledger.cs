using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace WinDiskLens.Core
{
    public sealed class ThresholdBucket
    {
        public int Count { get; set; }
        public long AllocatedBytes { get; set; }
    }

    public sealed class ReconciliationResult
    {
        public long? CapacityBytes { get; set; }
        public long? FreeBytes { get; set; }
        public long? AvailableBytes { get; set; }
        public long? UsedBytes { get; set; }
        public double? UsedPercent { get; set; }
        public long AccountedBytes { get; set; }
        public long? DifferenceBytes { get; set; }
        public long? ChangeBytes { get; set; }
        public long UnknownPurposeBytes { get; set; }
        public long SharedBytes { get; set; }
        public bool NegativeDifference { get; set; }
        public List<string> Warnings { get; set; }

        public ReconciliationResult()
        {
            Warnings = new List<string>();
        }
    }

    public sealed class SpaceLedger
    {
        public const long MiB100 = 100L * 1024L * 1024L;
        public const long MiB500 = 500L * 1024L * 1024L;
        public const long GiB1 = 1024L * 1024L * 1024L;

        private readonly string _rootPath;
        private readonly string _expectedVolumeSerial;
        private readonly Dictionary<string, LedgerObject> _objectsByKey;
        private readonly HashSet<string> _removedConflictKeys;
        private readonly Dictionary<string, DirectoryNode> _directoriesByPath;
        private readonly List<IssueRecord> _issues;
        private readonly List<EnumeratedEntry> _unmeasurableFiles;
        private readonly DirectoryNode _sharedVirtualNode;
        private int _nextDirId;

        public long ScannedPaths { get; private set; }
        public long SkippedDirectories { get; private set; }
        public long UnmeasurableCount { get; private set; }
        public long DirectoriesScanned { get; private set; }
        public bool BudgetTruncated { get; set; }
        public List<string> TruncationNotes { get; private set; }

        public SpaceLedger(string rootPath, string expectedVolumeSerial)
        {
            _rootPath = NormalizeDisplayPath(rootPath);
            _expectedVolumeSerial = expectedVolumeSerial;
            _objectsByKey = new Dictionary<string, LedgerObject>(StringComparer.OrdinalIgnoreCase);
            _removedConflictKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _directoriesByPath = new Dictionary<string, DirectoryNode>(StringComparer.OrdinalIgnoreCase);
            _issues = new List<IssueRecord>();
            _unmeasurableFiles = new List<EnumeratedEntry>();
            TruncationNotes = new List<string>();
            _nextDirId = 1;

            DirectoryNode rootNode = EnsureDirectory(_rootPath);
            _sharedVirtualNode = new DirectoryNode
            {
                Id = "d_shared",
                ParentId = rootNode.Id,
                Name = "共享对象（硬链接去重节点）",
                Path = "<SHARED_OBJECTS>",
                Depth = 1,
                IsVirtualShared = true,
                CoverageStatus = "virtual"
            };
        }

        public DirectoryNode SharedVirtualNode { get { return _sharedVirtualNode; } }
        public ICollection<LedgerObject> Objects { get { return _objectsByKey.Values; } }
        public ICollection<DirectoryNode> Directories { get { return _directoriesByPath.Values; } }
        public List<IssueRecord> Issues { get { return _issues; } }
        public List<EnumeratedEntry> UnmeasurableFiles { get { return _unmeasurableFiles; } }

        public DirectoryNode EnsureDirectory(string displayPath)
        {
            string norm = NormalizeDisplayPath(displayPath);
            DirectoryNode existing;
            if (_directoriesByPath.TryGetValue(norm, out existing))
            {
                return existing;
            }

            string parentPath = GetParentPath(norm);
            DirectoryNode parent = null;
            int depth = 0;
            if (!string.IsNullOrEmpty(parentPath) && !string.Equals(parentPath, norm, StringComparison.OrdinalIgnoreCase))
            {
                parent = EnsureDirectory(parentPath);
                depth = parent.Depth + 1;
            }

            string name = norm;
            if (parent != null)
            {
                int idx = norm.LastIndexOf('\\');
                name = idx >= 0 && idx + 1 < norm.Length ? norm.Substring(idx + 1) : norm;
            }

            DirectoryNode node = new DirectoryNode
            {
                Id = "d" + (_nextDirId++).ToString(CultureInfo.InvariantCulture),
                ParentId = parent == null ? null : parent.Id,
                Name = name,
                Path = norm,
                Depth = depth,
                IsVirtualShared = false
            };
            _directoriesByPath[norm] = node;
            return node;
        }

        public void RecordDirectoryScanned(string displayPath)
        {
            EnsureDirectory(displayPath);
            DirectoriesScanned++;
        }

        public void RecordSkippedDirectory(string displayPath, string reason, int? errorCode, string message)
        {
            SkippedDirectories++;
            DirectoryNode parent = EnsureDirectory(GetParentPath(NormalizeDisplayPath(displayPath)));
            parent.ErrorCount++;
            if (reason == "accessDenied")
            {
                parent.CoverageStatus = "partial";
            }
            AddIssue("enumerate", reason, errorCode, displayPath, message);
        }

        public void AddIssue(string stage, string reason, int? errorCode, string path, string message)
        {
            _issues.Add(new IssueRecord
            {
                Stage = stage,
                Reason = reason,
                ErrorCode = errorCode,
                Path = path,
                Message = message
            });
        }

        public void RecordFile(EnumeratedEntry entry, FileMetadataResult meta)
        {
            ScannedPaths++;
            string normPath = NormalizeDisplayPath(entry.DisplayPath);
            string parentPath = NormalizeDisplayPath(entry.ParentPath);
            DirectoryNode parentDir = EnsureDirectory(parentPath);

            if (meta == null || !meta.Success || string.IsNullOrEmpty(meta.VolumeSerial) || string.IsNullOrEmpty(meta.FileId) || !meta.AllocatedBytes.HasValue)
            {
                UnmeasurableCount++;
                _unmeasurableFiles.Add(entry);
                parentDir.ErrorCount++;
                if (meta != null && meta.ErrorReason == "accessDenied")
                {
                    parentDir.CoverageStatus = "partial";
                }
                AddIssue(
                    "metadata",
                    meta == null ? "metadataMissing" : (meta.ErrorReason ?? "unmeasurable"),
                    meta == null ? (int?)null : meta.Win32ErrorCode,
                    normPath,
                    "文件无法可靠计量，不计入已解释空间");
                return;
            }

            if (!string.IsNullOrEmpty(_expectedVolumeSerial) &&
                !string.Equals(meta.VolumeSerial, _expectedVolumeSerial, StringComparison.OrdinalIgnoreCase))
            {
                // Cross-volume object must never merge into target volume ledger.
                UnmeasurableCount++;
                AddIssue("metadata", "crossVolumeObjectSkipped", null, normPath, "对象卷标识与扫描卷不一致，已跳过");
                return;
            }

            string objectKey = meta.VolumeSerial + ":" + meta.FileId;
            if (_removedConflictKeys.Contains(objectKey))
            {
                return;
            }

            LedgerObject existing;
            if (_objectsByKey.TryGetValue(objectKey, out existing))
            {
                // Duplicate enumeration of the exact same path counts once.
                for (int i = 0; i < existing.ObservedPaths.Count; i++)
                {
                    if (string.Equals(existing.ObservedPaths[i], normPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }

                // Conflicting size on the same objectKey indicates concurrent modification.
                if (existing.AllocatedBytes != meta.AllocatedBytes.Value)
                {
                    RemoveConflictingObject(existing, normPath);
                    return;
                }

                // Promote from exclusive to shared if this is the second distinct path.
                if (!existing.IsShared)
                {
                    AddExclusiveToAncestors(existing.PrimaryDirectoryPath, -existing.AllocatedBytes, -1);
                    AddSharedRefToAncestors(existing.PrimaryDirectoryPath, existing.AllocatedBytes);
                    existing.IsShared = true;
                    existing.Tags.Add("shared");
                    _sharedVirtualNode.ExclusiveBytes = checked(_sharedVirtualNode.ExclusiveBytes + existing.AllocatedBytes);
                    _sharedVirtualNode.FileCount++;
                }

                existing.ObservedPaths.Add(normPath);
                if (meta.LinkCount > existing.LinkCount)
                {
                    existing.LinkCount = meta.LinkCount;
                }
                existing.UncoveredLinks = existing.LinkCount > existing.ObservedPaths.Count;
                AddSharedRefToAncestors(parentPath, existing.AllocatedBytes);
                return;
            }

            LedgerObject obj = new LedgerObject
            {
                ObjectKey = objectKey,
                VolumeSerial = meta.VolumeSerial,
                FileId = meta.FileId,
                AllocatedBytes = meta.AllocatedBytes.Value,
                LogicalBytes = meta.LogicalBytes,
                AllocationSource = meta.AllocationSource ?? "unknown",
                LinkCount = meta.LinkCount > 0 ? meta.LinkCount : 1,
                PrimaryPath = normPath,
                PrimaryDirectoryPath = parentPath,
                Name = entry.Name,
                Extension = Path.GetExtension(entry.Name) ?? string.Empty,
                ModifiedUtc = entry.ModifiedUtc,
                IsSparse = meta.IsSparse,
                IsCompressed = meta.IsCompressed,
                IsCloud = meta.IsCloudPlaceholder
            };
            obj.ObservedPaths.Add(normPath);
            if (obj.IsSparse) obj.Tags.Add("sparse");
            if (obj.IsCompressed) obj.Tags.Add("compressed");
            if (obj.IsCloud) obj.Tags.Add("cloud");
            if (obj.AllocatedBytes >= MiB100) obj.Tags.Add("large");

            bool isMultiLink = obj.LinkCount > 1;
            if (isMultiLink)
            {
                obj.IsShared = true;
                obj.UncoveredLinks = obj.LinkCount > 1;
                obj.Tags.Add("shared");
                _sharedVirtualNode.ExclusiveBytes = checked(_sharedVirtualNode.ExclusiveBytes + obj.AllocatedBytes);
                _sharedVirtualNode.FileCount++;
                AddSharedRefToAncestors(parentPath, obj.AllocatedBytes);
            }
            else
            {
                AddExclusiveToAncestors(parentPath, obj.AllocatedBytes, 1);
            }

            _objectsByKey[objectKey] = obj;
        }

        private void RemoveConflictingObject(LedgerObject existing, string conflictingPath)
        {
            _objectsByKey.Remove(existing.ObjectKey);
            _removedConflictKeys.Add(existing.ObjectKey);
            UnmeasurableCount++;

            if (existing.IsShared)
            {
                _sharedVirtualNode.ExclusiveBytes = checked(_sharedVirtualNode.ExclusiveBytes - existing.AllocatedBytes);
                _sharedVirtualNode.FileCount--;
                for (int i = 0; i < existing.ObservedPaths.Count; i++)
                {
                    AddSharedRefToAncestors(GetParentPath(existing.ObservedPaths[i]), -existing.AllocatedBytes);
                }
            }
            else
            {
                AddExclusiveToAncestors(existing.PrimaryDirectoryPath, -existing.AllocatedBytes, -1);
            }

            AddIssue("reconcile", "concurrentAttributeConflict", null, conflictingPath, "同一文件标识在不同路径返回矛盾分配量，已移出主账");
        }

        private void AddExclusiveToAncestors(string dirPath, long deltaBytes, int deltaCount)
        {
            string current = NormalizeDisplayPath(dirPath);
            while (!string.IsNullOrEmpty(current))
            {
                DirectoryNode node = EnsureDirectory(current);
                node.ExclusiveBytes = checked(node.ExclusiveBytes + deltaBytes);
                node.FileCount += deltaCount;
                string parent = GetParentPath(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = parent;
            }
        }

        private void AddSharedRefToAncestors(string dirPath, long deltaBytes)
        {
            string current = NormalizeDisplayPath(dirPath);
            while (!string.IsNullOrEmpty(current))
            {
                DirectoryNode node = EnsureDirectory(current);
                node.SharedRefBytes = checked(node.SharedRefBytes + deltaBytes);
                string parent = GetParentPath(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = parent;
            }
        }

        public long ComputeAccountedBytes()
        {
            long sum = 0;
            foreach (LedgerObject obj in _objectsByKey.Values)
            {
                sum = checked(sum + obj.AllocatedBytes);
            }
            return sum;
        }

        public ReconciliationResult Reconcile(VolumeSnapshot start, VolumeSnapshot end)
        {
            ReconciliationResult res = new ReconciliationResult();
            res.AccountedBytes = ComputeAccountedBytes();
            res.SharedBytes = _sharedVirtualNode.ExclusiveBytes;

            long unknownBytes = 0;
            foreach (LedgerObject obj in _objectsByKey.Values)
            {
                if (obj.CategoryCode == "12")
                {
                    unknownBytes = checked(unknownBytes + obj.AllocatedBytes);
                }
            }
            res.UnknownPurposeBytes = unknownBytes;

            if (end != null)
            {
                res.CapacityBytes = end.CapacityBytes;
                res.FreeBytes = end.FreeBytes;
                res.AvailableBytes = end.AvailableBytes;
                if (end.QuotaLimited)
                {
                    res.Warnings.Add("卷空闲量与当前用户可用量存在配额差异，整卷已用量仅基于整卷容量与整卷空闲量计算");
                }
            }

            if (res.CapacityBytes.HasValue && res.FreeBytes.HasValue && res.CapacityBytes.Value > 0)
            {
                res.UsedBytes = checked(res.CapacityBytes.Value - res.FreeBytes.Value);
                res.UsedPercent = Math.Round((100.0 * res.UsedBytes.Value) / res.CapacityBytes.Value, 2, MidpointRounding.AwayFromZero);
                res.DifferenceBytes = checked(res.UsedBytes.Value - res.AccountedBytes);
                if (res.DifferenceBytes.Value < 0)
                {
                    res.NegativeDifference = true;
                    res.Warnings.Add("对账出现负差（已测文件分配量大于卷已用量），可能因扫描期间文件变动或口径差异，已禁用占比图");
                }
            }
            else
            {
                res.Warnings.Add("卷容量或空闲量缺失或为零，无法计算整卷已用量与差额");
            }

            if (start != null && end != null &&
                start.CapacityBytes.HasValue && start.FreeBytes.HasValue &&
                end.CapacityBytes.HasValue && end.FreeBytes.HasValue)
            {
                long usedStart = checked(start.CapacityBytes.Value - start.FreeBytes.Value);
                long usedEnd = checked(end.CapacityBytes.Value - end.FreeBytes.Value);
                res.ChangeBytes = checked(usedEnd - usedStart);
            }

            return res;
        }

        public Dictionary<string, ThresholdBucket> ComputeThresholds()
        {
            ThresholdBucket b100 = new ThresholdBucket();
            ThresholdBucket b500 = new ThresholdBucket();
            ThresholdBucket b1g = new ThresholdBucket();

            foreach (LedgerObject obj in _objectsByKey.Values)
            {
                if (obj.AllocatedBytes >= MiB100)
                {
                    b100.Count++;
                    b100.AllocatedBytes = checked(b100.AllocatedBytes + obj.AllocatedBytes);
                }
                if (obj.AllocatedBytes >= MiB500)
                {
                    b500.Count++;
                    b500.AllocatedBytes = checked(b500.AllocatedBytes + obj.AllocatedBytes);
                }
                if (obj.AllocatedBytes >= GiB1)
                {
                    b1g.Count++;
                    b1g.AllocatedBytes = checked(b1g.AllocatedBytes + obj.AllocatedBytes);
                }
            }

            Dictionary<string, ThresholdBucket> dict = new Dictionary<string, ThresholdBucket>();
            dict["gte100MiB"] = b100;
            dict["gte500MiB"] = b500;
            dict["gte1GiB"] = b1g;
            return dict;
        }

        public static string NormalizeDisplayPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string p = path.Replace('/', '\\');
            if (p.Length == 2 && p[1] == ':')
            {
                return p + @"\";
            }
            if (p.Length > 3 && p.EndsWith(@"\", StringComparison.Ordinal))
            {
                p = p.TrimEnd('\\');
            }
            return p;
        }

        public static string GetParentPath(string normPath)
        {
            if (string.IsNullOrEmpty(normPath)) return string.Empty;
            if (normPath.Length <= 3 && normPath.EndsWith(@":\", StringComparison.Ordinal))
            {
                return normPath;
            }
            int idx = normPath.LastIndexOf('\\');
            if (idx <= 2)
            {
                return normPath.Substring(0, 3);
            }
            return normPath.Substring(0, idx);
        }
    }
}
