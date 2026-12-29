using System;
using System.Collections.Generic;
using System.Linq;
using WinDiskLens.Core;

namespace WinDiskLens.Analysis
{
    public sealed class RuleDefinition
    {
        public string RuleId { get; set; }
        public int Version { get; set; }
        public string ProductKey { get; set; }
        public string ProductName { get; set; }
        public List<string> SupportedVersions { get; set; }
        public string Root { get; set; }
        public List<string> Segments { get; set; }
        public string Match { get; set; }
        public string Category { get; set; }
        public RiskLevel RiskFloor { get; set; }
        public List<string> Tags { get; set; }
        public List<string> Requires { get; set; }
        public List<string> ExcludeTags { get; set; }
        public string AdviceKey { get; set; }
        public string Evidence { get; set; }
        public int PriorityGroup { get; set; }

        public RuleDefinition()
        {
            SupportedVersions = new List<string>();
            Segments = new List<string>();
            Tags = new List<string>();
            Requires = new List<string>();
            ExcludeTags = new List<string>();
        }
    }

    public sealed class RuleValidationException : Exception
    {
        public RuleValidationException(string message) : base(message) { }
    }

    public sealed class ClassifierEngine
    {
        private static readonly HashSet<string> ValidCategories = new HashSet<string>
        {
            "01", "02", "03", "04", "05", "06", "07", "08", "09", "10", "11", "12"
        };

        private static readonly HashSet<string> ValidRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SystemDrive", "Windows", "ProgramFiles", "ProgramFilesX86", "ProgramData",
            "LocalAppData", "LocalLowAppData", "RoamingAppData", "UserProfile",
            "KnownDocuments", "KnownDownloads", "KnownDesktop", "KnownPictures", "KnownVideos",
            "Temp", "RecycleBin"
        };

        private readonly List<RuleDefinition> _rules;
        private readonly Dictionary<string, string> _roots;
        private readonly DateTime _referenceUtc;

        public ClassifierEngine(
            IEnumerable<RuleDefinition> protectionRules,
            IEnumerable<RuleDefinition> productRules,
            IEnumerable<RuleDefinition> genericRules,
            Dictionary<string, string> resolvedRoots,
            DateTime referenceUtc)
        {
            _rules = new List<RuleDefinition>();
            _roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _referenceUtc = referenceUtc;

            if (resolvedRoots != null)
            {
                foreach (KeyValuePair<string, string> kv in resolvedRoots)
                {
                    if (!string.IsNullOrEmpty(kv.Value))
                    {
                        _roots[kv.Key] = SpaceLedger.NormalizeDisplayPath(kv.Value);
                    }
                }
            }

            HashSet<string> seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddValidated(protectionRules, 1, seenIds);
            AddValidated(productRules, 3, seenIds);
            AddValidated(genericRules, 4, seenIds);
        }

        private void AddValidated(IEnumerable<RuleDefinition> batch, int group, HashSet<string> seenIds)
        {
            if (batch == null) return;
            foreach (RuleDefinition rule in batch)
            {
                ValidateRule(rule, seenIds);
                rule.PriorityGroup = group;
                _rules.Add(rule);
            }
        }

        public static void ValidateRule(RuleDefinition rule, HashSet<string> seenIds)
        {
            if (rule == null || string.IsNullOrEmpty(rule.RuleId))
            {
                throw new RuleValidationException("规则缺少 ruleId");
            }
            if (!seenIds.Add(rule.RuleId))
            {
                throw new RuleValidationException("存在重复规则编号: " + rule.RuleId);
            }
            if (!ValidCategories.Contains(rule.Category))
            {
                throw new RuleValidationException("未知主分类编码: " + rule.Category + " (" + rule.RuleId + ")");
            }
            if (!ValidRoots.Contains(rule.Root))
            {
                throw new RuleValidationException("不允许的规则根路径: " + rule.Root + " (" + rule.RuleId + ")");
            }
            if (rule.Segments == null || rule.Segments.Count == 0)
            {
                throw new RuleValidationException("规则路径段不能为空: " + rule.RuleId);
            }
            for (int i = 0; i < rule.Segments.Count; i++)
            {
                string seg = rule.Segments[i];
                if (string.IsNullOrEmpty(seg) || seg.Contains("..") || seg.Contains("*") || seg.Contains("?"))
                {
                    throw new RuleValidationException("规则包含非法路径跳转或通配符: " + rule.RuleId);
                }
            }
        }

        public void ClassifyAll(SpaceLedger ledger, InventoryBundle inventory)
        {
            Dictionary<string, List<string>> installedVersions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (inventory != null && inventory.InstalledItems != null)
            {
                for (int i = 0; i < inventory.InstalledItems.Count; i++)
                {
                    InventoryItem item = inventory.InstalledItems[i];
                    if (string.IsNullOrEmpty(item.ProductKey)) continue;
                    List<string> vers;
                    if (!installedVersions.TryGetValue(item.ProductKey, out vers))
                    {
                        vers = new List<string>();
                        installedVersions[item.ProductKey] = vers;
                    }
                    if (!string.IsNullOrEmpty(item.Version))
                    {
                        vers.Add(item.Version);
                    }
                }
            }

            foreach (LedgerObject obj in ledger.Objects)
            {
                ClassifyObject(obj, installedVersions);
            }
        }

        private void ClassifyObject(LedgerObject obj, Dictionary<string, List<string>> installedVersions)
        {
            DateTime mod;
            if (!string.IsNullOrEmpty(obj.ModifiedUtc) && DateTime.TryParse(obj.ModifiedUtc, out mod))
            {
                if ((_referenceUtc - mod.ToUniversalTime()).TotalDays >= 180.0)
                {
                    obj.Tags.Add("oldModified");
                }
            }

            // Evaluate rules across ALL observed paths of the object so cross-app shared hardlinks are caught.
            List<string> pathsToCheck = (obj.ObservedPaths != null && obj.ObservedPaths.Count > 0)
                ? obj.ObservedPaths
                : new List<string> { obj.PrimaryPath };

            List<RuleDefinition> matched = new List<RuleDefinition>();
            HashSet<string> matchedProductsAcrossPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int p = 0; p < pathsToCheck.Count; p++)
            {
                string currentPath = pathsToCheck[p];
                List<RuleDefinition> pathMatches = new List<RuleDefinition>();
                for (int i = 0; i < _rules.Count; i++)
                {
                    RuleDefinition rule = _rules[i];
                    if (MatchesRule(currentPath, rule))
                    {
                        pathMatches.Add(rule);
                        if (!matched.Contains(rule))
                        {
                            matched.Add(rule);
                        }
                    }
                }
                if (pathMatches.Count > 0)
                {
                    RuleDefinition pathBest = pathMatches
                        .OrderBy(r => GetEffectivePrecedence(r))
                        .ThenByDescending(r => GetSpecificityScore(r))
                        .ThenBy(r => r.RuleId, StringComparer.OrdinalIgnoreCase)
                        .First();
                    if (!string.IsNullOrEmpty(pathBest.ProductKey))
                    {
                        matchedProductsAcrossPaths.Add(pathBest.ProductKey);
                    }
                }
            }

            if (matched.Count == 0)
            {
                obj.CategoryCode = "12";
                obj.Risk = RiskLevel.Unknown;
                obj.EvidenceIds.Add("unclassified");
                return;
            }

            if (matchedProductsAcrossPaths.Count > 1)
            {
                obj.HasAttributionConflict = true;
                obj.ProductKey = null;
                obj.CategoryCode = "12";
                obj.Risk = RiskLevel.Unknown;
                obj.EvidenceIds.Add("crossPathAttributionConflict:" + string.Join(",", matchedProductsAcrossPaths.ToArray()));
                return;
            }

            RuleDefinition best = matched
                .OrderBy(r => GetEffectivePrecedence(r))
                .ThenByDescending(r => GetSpecificityScore(r))
                .ThenBy(r => r.RuleId, StringComparer.OrdinalIgnoreCase)
                .First();

            List<string> competingProducts = matched
                .Where(r => !string.IsNullOrEmpty(r.ProductKey) && GetSpecificityScore(r) == GetSpecificityScore(best))
                .Select(r => r.ProductKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (competingProducts.Count > 1)
            {
                obj.HasAttributionConflict = true;
                obj.ProductKey = null;
                obj.CategoryCode = "12";
                obj.Risk = RiskLevel.Unknown;
                obj.EvidenceIds.Add("attributionConflict:" + string.Join(",", competingProducts.ToArray()));
                return;
            }

            obj.CategoryCode = best.Category;
            obj.ProductKey = best.ProductKey;
            obj.ProductName = best.ProductName;
            obj.Risk = best.RiskFloor;
            obj.EvidenceIds.Add(best.RuleId);

            for (int i = 0; i < best.Tags.Count; i++)
            {
                obj.Tags.Add(best.Tags[i]);
            }

            for (int i = 0; i < matched.Count; i++)
            {
                if (matched[i].RiskFloor == RiskLevel.Protected)
                {
                    obj.Tags.Add("protected");
                    if (obj.Risk != RiskLevel.Protected && best.Category != "08" && best.Category != "09")
                    {
                        obj.Risk = RiskLevel.Protected;
                    }
                }
            }

            if (obj.Tags.Contains("regenerable"))
            {
                bool excluded = obj.Tags.Contains("protected") || obj.Tags.Contains("shared") || obj.Tags.Contains("cloud") || obj.Tags.Contains("userContent");
                bool identityKnown = string.IsNullOrEmpty(best.ProductKey) || installedVersions.ContainsKey(best.ProductKey);
                bool missingIdentity = best.Requires.Contains("exactProductIdentity") && !identityKnown;

                bool versionUnsupported = false;
                if (!string.IsNullOrEmpty(best.ProductKey) && best.SupportedVersions.Count > 0)
                {
                    List<string> vers;
                    if (!installedVersions.TryGetValue(best.ProductKey, out vers) || !MatchesAnySupportedVersion(vers, best.SupportedVersions))
                    {
                        versionUnsupported = true;
                    }
                }

                if (excluded || missingIdentity || versionUnsupported)
                {
                    obj.Tags.Remove("regenerable");
                    if (obj.Risk == RiskLevel.Low)
                    {
                        obj.Risk = excluded ? RiskLevel.High : RiskLevel.Unknown;
                    }
                }
            }
        }

        public static bool MatchesAnySupportedVersion(List<string> installedVersions, List<string> supportedPatterns)
        {
            if (installedVersions == null || installedVersions.Count == 0) return false;
            for (int i = 0; i < installedVersions.Count; i++)
            {
                string v = installedVersions[i];
                if (string.IsNullOrEmpty(v)) continue;
                for (int j = 0; j < supportedPatterns.Count; j++)
                {
                    string pat = supportedPatterns[j];
                    if (string.IsNullOrEmpty(pat)) continue;
                    if (string.Equals(v, pat, StringComparison.OrdinalIgnoreCase)) return true;
                    if (pat.EndsWith(".*", StringComparison.Ordinal))
                    {
                        string prefix = pat.Substring(0, pat.Length - 1);
                        if (v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    else if (pat.EndsWith("+", StringComparison.Ordinal))
                    {
                        string minStr = pat.Substring(0, pat.Length - 1);
                        Version minVer;
                        Version curVer;
                        if (TryParseLooseVersion(minStr, out minVer) && TryParseLooseVersion(v, out curVer) && curVer >= minVer)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool TryParseLooseVersion(string raw, out Version parsed)
        {
            parsed = null;
            if (string.IsNullOrEmpty(raw)) return false;
            string cleaned = raw.Trim();
            if (cleaned.IndexOf('.') < 0)
            {
                cleaned = cleaned + ".0";
            }
            return Version.TryParse(cleaned, out parsed);
        }

        private static int GetEffectivePrecedence(RuleDefinition rule)
        {
            if (rule.RuleId == "protect.windows.root.v1") return 50;
            if (rule.PriorityGroup == 1) return 10;
            if (rule.Category == "11" || rule.Category == "03") return 20;
            if (!string.IsNullOrEmpty(rule.ProductKey)) return 30;
            return 40;
        }

        private static int GetSpecificityScore(RuleDefinition rule)
        {
            if (rule.Segments.Count == 1 && rule.Segments[0] == ".") return 0;
            return rule.Segments.Count * 10 + (rule.Match == "exact" ? 5 : 0);
        }

        private bool MatchesRule(string filePath, RuleDefinition rule)
        {
            string rootBase;
            if (!_roots.TryGetValue(rule.Root, out rootBase) || string.IsNullOrEmpty(rootBase))
            {
                return false;
            }

            string target = rootBase;
            if (!(rule.Segments.Count == 1 && rule.Segments[0] == "."))
            {
                for (int i = 0; i < rule.Segments.Count; i++)
                {
                    target = target.EndsWith(@"\", StringComparison.Ordinal)
                        ? target + rule.Segments[i]
                        : target + @"\" + rule.Segments[i];
                }
            }
            target = SpaceLedger.NormalizeDisplayPath(target);
            string normFile = SpaceLedger.NormalizeDisplayPath(filePath);

            if (rule.Match == "exact")
            {
                return string.Equals(normFile, target, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(normFile, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string prefix = target.EndsWith(@"\", StringComparison.Ordinal) ? target : target + @"\";
            return normFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }
}
