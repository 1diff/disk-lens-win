using System;
using System.Collections.Generic;
using System.Linq;
using WinDiskLens.Core;

namespace WinDiskLens.Analysis
{
    public sealed class ApplicationSummary
    {
        public string ProductKey { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string UserScope { get; set; }
        public long InstallBytes { get; set; }
        public long DataBytes { get; set; }
        public long CacheBytes { get; set; }
        public long LogBytes { get; set; }
        public long OtherBytes { get; set; }
        public long TotalBytes { get; set; }
        public List<string> Evidence { get; set; }
        public List<string> Paths { get; set; }
        public bool IsSpecialBucket { get; set; }

        public ApplicationSummary()
        {
            Evidence = new List<string>();
            Paths = new List<string>();
        }
    }

    public static class AttributionEngine
    {
        public static List<ApplicationSummary> Aggregate(SpaceLedger ledger, InventoryBundle inventory)
        {
            Dictionary<string, InventoryItem> invMap = new Dictionary<string, InventoryItem>(StringComparer.OrdinalIgnoreCase);
            if (inventory != null && inventory.InstalledItems != null)
            {
                for (int i = 0; i < inventory.InstalledItems.Count; i++)
                {
                    InventoryItem item = inventory.InstalledItems[i];
                    if (!string.IsNullOrEmpty(item.ProductKey) && !invMap.ContainsKey(item.ProductKey))
                    {
                        invMap[item.ProductKey] = item;
                    }
                }
            }

            Dictionary<string, ApplicationSummary> buckets = new Dictionary<string, ApplicationSummary>(StringComparer.OrdinalIgnoreCase);

            foreach (LedgerObject obj in ledger.Objects)
            {
                string key;
                string name;
                string version = null;
                string scope = "systemOrCurrentUser";
                bool special = false;

                if (obj.HasAttributionConflict || (obj.IsShared && string.IsNullOrEmpty(obj.ProductKey)))
                {
                    key = "__shared_or_conflict__";
                    name = "共享对象或归属冲突";
                    special = true;
                }
                else if (string.IsNullOrEmpty(obj.ProductKey))
                {
                    key = "__unassigned__";
                    name = "无应用归属（系统、个人或通用文件）";
                    special = true;
                }
                else
                {
                    key = obj.ProductKey;
                    InventoryItem inv;
                    if (invMap.TryGetValue(key, out inv))
                    {
                        name = !string.IsNullOrEmpty(obj.ProductName) ? obj.ProductName : inv.DisplayName;
                        version = inv.Version;
                        scope = inv.UserScope ?? scope;
                    }
                    else
                    {
                        name = !string.IsNullOrEmpty(obj.ProductName) ? obj.ProductName : key;
                    }
                }

                ApplicationSummary summary;
                if (!buckets.TryGetValue(key, out summary))
                {
                    summary = new ApplicationSummary
                    {
                        ProductKey = key,
                        Name = name,
                        Version = version,
                        UserScope = scope,
                        IsSpecialBucket = special
                    };
                    buckets[key] = summary;
                }

                summary.TotalBytes = checked(summary.TotalBytes + obj.AllocatedBytes);
                if (obj.CategoryCode == "04") summary.InstallBytes = checked(summary.InstallBytes + obj.AllocatedBytes);
                else if (obj.CategoryCode == "05") summary.DataBytes = checked(summary.DataBytes + obj.AllocatedBytes);
                else if (obj.CategoryCode == "07") summary.CacheBytes = checked(summary.CacheBytes + obj.AllocatedBytes);
                else if (obj.CategoryCode == "09") summary.LogBytes = checked(summary.LogBytes + obj.AllocatedBytes);
                else summary.OtherBytes = checked(summary.OtherBytes + obj.AllocatedBytes);

                for (int i = 0; i < obj.EvidenceIds.Count; i++)
                {
                    if (!summary.Evidence.Contains(obj.EvidenceIds[i]))
                    {
                        summary.Evidence.Add(obj.EvidenceIds[i]);
                    }
                }
                if (!string.IsNullOrEmpty(obj.PrimaryDirectoryPath) && summary.Paths.Count < 8 && !summary.Paths.Contains(obj.PrimaryDirectoryPath))
                {
                    summary.Paths.Add(obj.PrimaryDirectoryPath);
                }
            }

            return buckets.Values
                .OrderByDescending(a => a.TotalBytes)
                .ThenBy(a => a.ProductKey, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
