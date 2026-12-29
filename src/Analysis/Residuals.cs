using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WinDiskLens.Core;

namespace WinDiskLens.Analysis
{
    public sealed class ResidualCandidateInput
    {
        public string ProductKey { get; set; }
        public string ProductName { get; set; }
        public string Version { get; set; }
        public string UserScope { get; set; }
        public string DirectoryId { get; set; }
        public string DirectoryPath { get; set; }
        public string InstallRootState { get; set; } // missing | accessDenied | unknown | exists
        public bool IsDedicatedVersionPath { get; set; }
        public bool IsSharedDependency { get; set; }
        public bool IsPortableSuspected { get; set; }
        public bool ReferencedByNewerVersion { get; set; }
        public bool HasAttributionConflict { get; set; }
        public string PrimaryCategory { get; set; }
        public RiskLevel DataRisk { get; set; }
        public long AllocatedBytes { get; set; }
        public string RetainNotice { get; set; }
    }

    public sealed class ResidualEvaluation
    {
        public string Id { get; set; }
        public string ProductKey { get; set; }
        public string ProductName { get; set; }
        public string Version { get; set; }
        public string UserScope { get; set; }
        public string DirectoryId { get; set; }
        public string DirectoryPath { get; set; }
        public long AllocatedBytes { get; set; }
        public ResidualStatus Status { get; set; }
        public RiskLevel Risk { get; set; }
        public string Category { get; set; }
        public List<string> Support { get; set; }
        public List<string> Against { get; set; }
        public List<string> Missing { get; set; }
        public string RuleId { get; set; }
        public string RetainNotice { get; set; }

        public ResidualEvaluation()
        {
            Support = new List<string>();
            Against = new List<string>();
            Missing = new List<string>();
        }
    }

    public static class ResidualEngine
    {
        private sealed class ProductGroupAcc
        {
            public string ProductKey;
            public string ProductName;
            public string PrimaryDirectoryPath;
            public string PrimaryCategory;
            public RiskLevel MaxRisk;
            public long AllocatedBytes;
            public bool HasInstallFiles;
            public bool HasUserData;
            public List<LedgerObject> Objects = new List<LedgerObject>();
        }

        public static List<ResidualEvaluation> DiscoverFromLedger(SpaceLedger ledger, InventoryBundle inventory)
        {
            Dictionary<string, ProductGroupAcc> groups = new Dictionary<string, ProductGroupAcc>(StringComparer.OrdinalIgnoreCase);

            foreach (LedgerObject obj in ledger.Objects)
            {
                if (string.IsNullOrEmpty(obj.ProductKey) || obj.AllocatedBytes <= 0)
                {
                    continue;
                }

                ProductGroupAcc acc;
                if (!groups.TryGetValue(obj.ProductKey, out acc))
                {
                    acc = new ProductGroupAcc
                    {
                        ProductKey = obj.ProductKey,
                        ProductName = string.IsNullOrEmpty(obj.ProductName) ? obj.ProductKey : obj.ProductName,
                        PrimaryDirectoryPath = obj.PrimaryDirectoryPath,
                        PrimaryCategory = obj.CategoryCode,
                        MaxRisk = obj.Risk
                    };
                    groups[obj.ProductKey] = acc;
                }

                acc.AllocatedBytes = checked(acc.AllocatedBytes + obj.AllocatedBytes);
                if (obj.CategoryCode == "04") acc.HasInstallFiles = true;
                if (obj.CategoryCode == "05" || obj.Tags.Contains("userContent")) acc.HasUserData = true;
                if ((int)obj.Risk > (int)acc.MaxRisk) acc.MaxRisk = obj.Risk;
                acc.Objects.Add(obj);
            }

            Dictionary<string, string> dirIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DirectoryNode d in ledger.Directories)
            {
                dirIdMap[d.Path] = d.Id;
            }

            List<ResidualEvaluation> results = new List<ResidualEvaluation>();
            int seq = 1;
            foreach (ProductGroupAcc acc in groups.Values.OrderByDescending(g => g.AllocatedBytes))
            {
                bool installed = inventory.InstalledItems.Any(i =>
                    string.Equals(i.ProductKey, acc.ProductKey, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(i.DisplayName) && !string.IsNullOrEmpty(acc.ProductName) &&
                     i.DisplayName.IndexOf(acc.ProductName, StringComparison.OrdinalIgnoreCase) >= 0));
                if (installed)
                {
                    continue;
                }

                // Match active processes, services, startup items, and scheduled tasks by target path or name.
                bool activeByPath = MatchesActiveReference(acc, inventory.Activities);
                if (activeByPath)
                {
                    continue;
                }

                string dirId;
                if (!dirIdMap.TryGetValue(acc.PrimaryDirectoryPath, out dirId))
                {
                    dirId = "d1";
                }

                // Never infer InstallRootState="missing" solely because no category-04 file was matched.
                string installState = acc.HasInstallFiles ? "exists" : "unknown";

                ResidualCandidateInput candidate = new ResidualCandidateInput
                {
                    ProductKey = acc.ProductKey,
                    ProductName = acc.ProductName,
                    Version = null,
                    UserScope = "currentUser",
                    DirectoryId = dirId,
                    DirectoryPath = acc.PrimaryDirectoryPath,
                    InstallRootState = installState,
                    IsDedicatedVersionPath = false,
                    IsPortableSuspected = acc.HasInstallFiles,
                    PrimaryCategory = acc.HasUserData ? "05" : acc.PrimaryCategory,
                    DataRisk = acc.HasUserData ? RiskLevel.High : acc.MaxRisk,
                    AllocatedBytes = acc.AllocatedBytes,
                    RetainNotice = acc.HasUserData
                        ? "检测到应用个人或业务数据，即便未在当前安装清单中发现也不得直接删除，请先核实并备份。"
                        : "缺少原安装根缺失与卸载历史完整证明，请先核实是否为便携版或其他账户安装。"
                };

                ResidualEvaluation ev = Evaluate("res" + (seq++).ToString(), candidate, inventory);
                if (ev.Status != ResidualStatus.None && ev.Status != ResidualStatus.ActiveOrReferenced)
                {
                    if (ev.Status == ResidualStatus.High || ev.Status == ResidualStatus.Medium)
                    {
                        for (int i = 0; i < acc.Objects.Count; i++)
                        {
                            acc.Objects[i].Tags.Add("suspectedResidual");
                        }
                    }
                    results.Add(ev);
                }
            }

            return results;
        }

        private static bool MatchesActiveReference(ProductGroupAcc acc, List<ActivityReference> activities)
        {
            if (activities == null || activities.Count == 0) return false;
            string shortKey = acc.ProductKey.Contains(".")
                ? acc.ProductKey.Substring(acc.ProductKey.LastIndexOf('.') + 1)
                : acc.ProductKey;

            for (int i = 0; i < activities.Count; i++)
            {
                ActivityReference act = activities[i];
                if (!string.IsNullOrEmpty(act.ProductKey) &&
                    string.Equals(act.ProductKey, acc.ProductKey, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (!string.IsNullOrEmpty(act.TargetPath) && !string.IsNullOrEmpty(shortKey) && shortKey.Length >= 3)
                {
                    string normTarget = SpaceLedger.NormalizeDisplayPath(act.TargetPath);
                    if (normTarget.IndexOf(@"\" + shortKey + @"\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        Path.GetFileNameWithoutExtension(normTarget).IndexOf(shortKey, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public static ResidualEvaluation Evaluate(
            string id,
            ResidualCandidateInput candidate,
            InventoryBundle inventory)
        {
            ResidualEvaluation res = new ResidualEvaluation
            {
                Id = id,
                ProductKey = candidate.ProductKey,
                ProductName = candidate.ProductName,
                Version = candidate.Version,
                UserScope = candidate.UserScope ?? "currentUser",
                DirectoryId = candidate.DirectoryId,
                DirectoryPath = candidate.DirectoryPath,
                AllocatedBytes = candidate.AllocatedBytes,
                Category = string.IsNullOrEmpty(candidate.PrimaryCategory) ? "10" : candidate.PrimaryCategory,
                Risk = candidate.DataRisk,
                RetainNotice = candidate.RetainNotice ?? string.Empty
            };

            if (string.IsNullOrEmpty(candidate.ProductKey))
            {
                res.Status = ResidualStatus.None;
                res.RuleId = "residual.none.v1";
                return res;
            }

            bool currentlyInstalled = inventory.InstalledItems.Any(i =>
                string.Equals(i.ProductKey, candidate.ProductKey, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(candidate.Version) || string.Equals(i.Version, candidate.Version, StringComparison.OrdinalIgnoreCase)));
            bool activeProcessOrRef = inventory.Activities.Any(a =>
                string.Equals(a.ProductKey, candidate.ProductKey, StringComparison.OrdinalIgnoreCase));

            if (currentlyInstalled || activeProcessOrRef || candidate.ReferencedByNewerVersion)
            {
                res.Status = ResidualStatus.ActiveOrReferenced;
                res.RuleId = "residual.active_or_referenced.v1";
                if (currentlyInstalled) res.Against.Add("sameVersionCurrentlyInstalled");
                if (activeProcessOrRef) res.Against.Add("activeProcessOrServiceReference");
                if (candidate.ReferencedByNewerVersion) res.Against.Add("referencedByNewerVersion");
                return res;
            }

            bool criticalSourceDegraded = inventory.SourceStatuses.Any(s =>
                (s.Name == "uninstallRegistry" || s.Name == "activities") &&
                (s.Status == SourceStatus.Denied || s.Status == SourceStatus.Unavailable || s.Status == SourceStatus.Partial));

            if (candidate.IsSharedDependency || candidate.HasAttributionConflict || candidate.IsPortableSuspected ||
                criticalSourceDegraded || candidate.InstallRootState == "accessDenied" || candidate.InstallRootState == "unknown")
            {
                res.Status = ResidualStatus.Insufficient;
                res.RuleId = "residual.insufficient.v1";
                if (candidate.IsSharedDependency) res.Against.Add("sharedDependency");
                if (candidate.HasAttributionConflict) res.Against.Add("attributionConflict");
                if (candidate.IsPortableSuspected) res.Against.Add("portableAppSuspected");
                if (criticalSourceDegraded) res.Missing.Add("inventoryOrActivityCoverageIncomplete");
                if (candidate.InstallRootState == "accessDenied") res.Missing.Add("installRootAccessDenied");
                if (candidate.InstallRootState == "unknown") res.Missing.Add("installRootStateUnknown");
                return res;
            }

            bool hasUninstallEvent = inventory.UninstallEvents.Any(e =>
                e.Succeeded &&
                string.Equals(e.ProductKey, candidate.ProductKey, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(candidate.Version) || string.Equals(e.Version, candidate.Version, StringComparison.OrdinalIgnoreCase)));

            if (hasUninstallEvent && candidate.IsDedicatedVersionPath)
            {
                res.Status = ResidualStatus.High;
                res.RuleId = "residual.high.v1";
                res.Support.Add("exactUninstallSucceeded");
                res.Support.Add("dedicatedVersionPath");
                res.Support.Add("inventoryAndActivityChecksClear");
                return res;
            }

            if (candidate.IsDedicatedVersionPath && candidate.InstallRootState == "missing")
            {
                res.Status = ResidualStatus.Medium;
                res.RuleId = "residual.medium.v1";
                res.Support.Add("dedicatedVersionPath");
                res.Support.Add("installRootConfirmedMissing");
                res.Support.Add("inventoryAndActivityChecksClear");
                res.Missing.Add("historicalUninstallEvent");
                return res;
            }

            res.Status = ResidualStatus.Low;
            res.RuleId = "residual.low.v1";
            res.Missing.Add("exactUninstallEventAndMissingRootProof");
            return res;
        }
    }
}
