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
        private readonly Dictionary<string, IssueGroupSummary> _issueGroups;
        private readonly List<EnumeratedEntry> _unmeasurableFiles;
        private readonly DirectoryNode _sharedVirtualNode;
        private readonly int _maxIssuesSampled;
        private int _nextDirId;

        public long ScannedPaths { get; private set; }
        public long SkippedDirectories { get; private set; }
        public long UnmeasurableCount { get; private set; }
        public long DirectoriesScanned { get; private set; }
        public long TotalIssueCount { get; private set; }
        public bool IssuesTruncated { get; private set; }
        public bool BudgetTruncated { get; set; }
        public List<string> TruncationNotes { get; private set; }

        public SpaceLedger(string rootPath, string expectedVolumeSerial)
            : this(rootPath, expectedVolumeSerial, 2000)
        {
        }

        public SpaceLedger(string rootPath, string expectedVolumeSerial, int maxIssuesSampled)
        {
            _rootPath = NormalizeDisplayPath(rootPath);
            _expectedVolumeSerial = expectedVolumeSerial;
            _maxIssuesSampled = maxIssuesSampled > 0 ? maxIssuesSampled : 2000;
            _objectsByKey = new Dictionary<string, LedgerObject>(StringComparer.OrdinalIgnoreCase);
            _removedConflictKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _directoriesByPath = new Dictionary<string, DirectoryNode>(StringComparer.OrdinalIgnoreCase);
            _issues = new List<IssueRecord>();
            _issueGroups = new Dictionary<string, IssueGroupSummary>(StringComparer.Ordinal);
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

        public List<IssueGroupSummary> GetIssueGroups()
        {
            return new List<IssueGroupSummary>(_issueGroups.Values);
        }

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

        public void RecordWorkerException(string displayPath, string message)
        {
            UnmeasurableCount++;
            AddIssue("metadata", "workerException", null, displayPath ?? string.Empty, message ?? "工作线程处理异常");
        }

        public void AddIssue(string stage, string reason, int? errorCode, string path, string message)
        {
            TotalIssueCount++;
            string codeStr = errorCode.HasValue ? errorCode.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
            string groupKey = (stage ?? string.Empty) + "|" + (reason ?? string.Empty) + "|" + codeStr;
            IssueGroupSummary grp;
            if (!_issueGroups.TryGetValue(groupKey, out grp))
            {
                grp = new IssueGroupSummary
                {
                    Stage = stage,
                    Reason = reason,
                    ErrorCode = errorCode
                };
                _issueGroups[groupKey] = grp;
            }
            grp.Count++;
            if (grp.Samples.Count < 5)
            {
                grp.Samples.Add(new IssueSample { Path = path, Message = message });
            }
            else
            {
                grp.Truncated = true;
            }

            if (_issues.Count < _maxIssuesSampled)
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
            else
            {
                IssuesTruncated = true;
            }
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
                if (_unmeasurableFiles.Count < _maxIssuesSampled)
                {
                    _unmeasurableFiles.Add(entry);
                }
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

        public List<LedgerObject> GetTopAllocatedFiles(int limit)
        {
            List<LedgerObject> top = new List<LedgerObject>();
            if (limit <= 0) return top;

            foreach (LedgerObject obj in _objectsByKey.Values)
            {
                if (top.Count == limit)
                {
                    LedgerObject tail = top[limit - 1];
                    if (CompareAllocatedDesc(obj, tail) >= 0)
                    {
                        continue;
                    }
                }
                InsertBounded(top, obj, limit, CompareAllocatedDesc);
            }
            return top;
        }

        public List<LedgerObject> GetTopLogicalFiles(int limit)
        {
            List<LedgerObject> top = new List<LedgerObject>();
            if (limit <= 0) return top;

            foreach (LedgerObject obj in _objectsByKey.Values)
            {
                if (!obj.LogicalBytes.HasValue)
                {
                    continue;
                }
                if (top.Count == limit)
                {
                    LedgerObject tail = top[limit - 1];
                    if (CompareLogicalDesc(obj, tail) >= 0)
                    {
                        continue;
                    }
                }
                InsertBounded(top, obj, limit, CompareLogicalDesc);
            }
            return top;
        }

        private static int CompareAllocatedDesc(LedgerObject a, LedgerObject b)
        {
            int cmp = b.AllocatedBytes.CompareTo(a.AllocatedBytes);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.PrimaryPath, b.PrimaryPath);
        }

        private static int CompareLogicalDesc(LedgerObject a, LedgerObject b)
        {
            long av = a.LogicalBytes.HasValue ? a.LogicalBytes.Value : -1L;
            long bv = b.LogicalBytes.HasValue ? b.LogicalBytes.Value : -1L;
            int cmp = bv.CompareTo(av);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.PrimaryPath, b.PrimaryPath);
        }

        private static void InsertBounded(List<LedgerObject> list, LedgerObject item, int limit, Comparison<LedgerObject> comparison)
        {
            int pos = list.Count;
            while (pos > 0 && comparison(item, list[pos - 1]) < 0)
            {
                pos--;
            }
            if (pos < limit)
            {
                list.Insert(pos, item);
                if (list.Count > limit)
                {
                    list.RemoveAt(limit);
                }
            }
        }

        public List<DirectoryNode> GetExportDirectories(int maxDirectories, IEnumerable<string> requiredDirectoryIds, out bool truncated)
        {
            truncated = false;
            if (maxDirectories <= 0 || _directoriesByPath.Count <= maxDirectories)
            {
                return new List<DirectoryNode>(_directoriesByPath.Values);
            }

            truncated = true;
            Dictionary<string, DirectoryNode> byId = new Dictionary<string, DirectoryNode>(StringComparer.Ordinal);
            foreach (DirectoryNode node in _directoriesByPath.Values)
            {
                byId[node.Id] = node;
            }

            Dictionary<string, DirectoryNode> selected = new Dictionary<string, DirectoryNode>(StringComparer.Ordinal);
            Func<DirectoryNode, bool> tryAddWithAncestors = delegate(DirectoryNode startNode)
            {
                List<DirectoryNode> chain = new List<DirectoryNode>();
                DirectoryNode cur = startNode;
                while (cur != null && !selected.ContainsKey(cur.Id))
                {
                    chain.Add(cur);
                    if (string.IsNullOrEmpty(cur.ParentId))
                    {
                        break;
                    }
                    DirectoryNode parentNode;
                    if (!byId.TryGetValue(cur.ParentId, out parentNode))
                    {
                        break;
                    }
                    cur = parentNode;
                }
                if (selected.Count + chain.Count > maxDirectories)
                {
                    return false;
                }
                for (int i = 0; i < chain.Count; i++)
                {
                    selected[chain[i].Id] = chain[i];
                }
                return true;
            };

            // 1. Always retain root directory (depth 0).
            foreach (DirectoryNode node in _directoriesByPath.Values)
            {
                if (node.Depth == 0)
                {
                    tryAddWithAncestors(node);
                    break;
                }
            }

            // 2. Retain directories referenced by exported files, residuals, or recommendations (largest first, hard-capped).
            if (requiredDirectoryIds != null && selected.Count < maxDirectories)
            {
                List<DirectoryNode> reqNodes = new List<DirectoryNode>();
                HashSet<string> seenReq = new HashSet<string>(StringComparer.Ordinal);
                foreach (string reqId in requiredDirectoryIds)
                {
                    if (string.IsNullOrEmpty(reqId) || !seenReq.Add(reqId)) continue;
                    DirectoryNode reqNode;
                    if (byId.TryGetValue(reqId, out reqNode))
                    {
                        reqNodes.Add(reqNode);
                    }
                }
                reqNodes.Sort(CompareDirectorySizeDesc);
                for (int i = 0; i < reqNodes.Count && selected.Count < maxDirectories; i++)
                {
                    tryAddWithAncestors(reqNodes[i]);
                }
            }

            // 3. Retain top depth-1 directories by size within remaining budget.
            if (selected.Count < maxDirectories)
            {
                int depth1Budget = maxDirectories - selected.Count;
                List<DirectoryNode> depth1Nodes = new List<DirectoryNode>();
                foreach (DirectoryNode node in _directoriesByPath.Values)
                {
                    if (node.Depth != 1 || selected.ContainsKey(node.Id))
                    {
                        continue;
                    }
                    if (depth1Nodes.Count == depth1Budget && CompareDirectorySizeDesc(node, depth1Nodes[depth1Budget - 1]) >= 0)
                    {
                        continue;
                    }
                    int pos = depth1Nodes.Count;
                    while (pos > 0 && CompareDirectorySizeDesc(node, depth1Nodes[pos - 1]) < 0)
                    {
                        pos--;
                    }
                    if (pos < depth1Budget)
                    {
                        depth1Nodes.Insert(pos, node);
                        if (depth1Nodes.Count > depth1Budget)
                        {
                            depth1Nodes.RemoveAt(depth1Budget);
                        }
                    }
                }
                for (int i = 0; i < depth1Nodes.Count && selected.Count < maxDirectories; i++)
                {
                    tryAddWithAncestors(depth1Nodes[i]);
                }
            }

            // 4. Fill remaining slots with largest directories + their ancestor chains, strictly capped at maxDirectories.
            int remaining = maxDirectories - selected.Count;
            if (remaining > 0)
            {
                List<DirectoryNode> topCandidates = new List<DirectoryNode>();
                foreach (DirectoryNode node in _directoriesByPath.Values)
                {
                    if (selected.ContainsKey(node.Id))
                    {
                        continue;
                    }
                    if (topCandidates.Count == remaining && CompareDirectorySizeDesc(node, topCandidates[remaining - 1]) >= 0)
                    {
                        continue;
                    }
                    int pos = topCandidates.Count;
                    while (pos > 0 && CompareDirectorySizeDesc(node, topCandidates[pos - 1]) < 0)
                    {
                        pos--;
                    }
                    if (pos < remaining)
                    {
                        topCandidates.Insert(pos, node);
                        if (topCandidates.Count > remaining)
                        {
                            topCandidates.RemoveAt(remaining);
                        }
                    }
                }

                for (int i = 0; i < topCandidates.Count && selected.Count < maxDirectories; i++)
                {
                    tryAddWithAncestors(topCandidates[i]);
                }
            }

            return new List<DirectoryNode>(selected.Values);
        }

        private static int CompareDirectorySizeDesc(DirectoryNode a, DirectoryNode b)
        {
            long sa = a.ExclusiveBytes + a.SharedRefBytes;
            long sb = b.ExclusiveBytes + b.SharedRefBytes;
            int cmp = sb.CompareTo(sa);
            if (cmp != 0) return cmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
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
