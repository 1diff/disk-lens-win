using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WinDiskLens.Core
{
    public sealed class DirectoryWalker
    {
        private readonly IFileEnumerator _enumerator;
        private readonly IFileMetadata _metadata;
        private readonly ScanBudget _budget;

        public DirectoryWalker(IFileEnumerator enumerator, IFileMetadata metadata, ScanBudget budget)
        {
            _enumerator = enumerator;
            _metadata = metadata;
            _budget = budget ?? new ScanBudget();
        }

        public RunStatus Walk(
            string rootDisplayPath,
            SpaceLedger ledger,
            CancellationToken cancellationToken,
            Action<ScanProgress> onProgress)
        {
            Stopwatch sw = Stopwatch.StartNew();
            DateTime lastProgress = DateTime.UtcNow;
            string rootNorm = SpaceLedger.NormalizeDisplayPath(rootDisplayPath);
            string rootInternal = NativeMethods.ToExtendedPath(rootNorm);

            int workers = _budget.WorkerCount;
            if (workers < 1) workers = 1;
            if (workers > 4) workers = 4;

            // Bounded queue keeps memory predictable while parallelizing metadata queries.
            BlockingCollection<EnumeratedEntry> fileQueue = new BlockingCollection<EnumeratedEntry>(workers * 256);
            object ledgerLock = new object();
            bool budgetReached = false;
            bool hadAccessIssues = false;

            Task[] consumerTasks = new Task[workers];
            for (int i = 0; i < workers; i++)
            {
                consumerTasks[i] = Task.Factory.StartNew(() =>
                {
                    foreach (EnumeratedEntry item in fileQueue.GetConsumingEnumerable())
                    {
                        if (cancellationToken.IsCancellationRequested || budgetReached)
                        {
                            continue;
                        }

                        FileMetadataResult meta = _metadata.Query(item);
                        lock (ledgerLock)
                        {
                            if (_budget.MaxObjectsForTesting.HasValue && ledger.Objects.Count >= _budget.MaxObjectsForTesting.Value)
                            {
                                budgetReached = true;
                                ledger.BudgetTruncated = true;
                                ledger.TruncationNotes.Add("达到测试对象预算上限，停止采集并输出部分结果");
                                continue;
                            }
                            ledger.RecordFile(item, meta);
                            if (meta == null || !meta.Success)
                            {
                                if (meta != null && meta.ErrorReason == "accessDenied")
                                {
                                    hadAccessIssues = true;
                                }
                            }
                        }
                    }
                });
            }

            Stack<KeyValuePair<string, string>> dirStack = new Stack<KeyValuePair<string, string>>();
            dirStack.Push(new KeyValuePair<string, string>(rootNorm, rootInternal));

            try
            {
                while (dirStack.Count > 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (budgetReached || CheckWorkingSetExceeded())
                    {
                        budgetReached = true;
                        lock (ledgerLock)
                        {
                            ledger.BudgetTruncated = true;
                            ledger.TruncationNotes.Add("进程工作集达到预算上限，提前停止目录枚举并保留已采集部分结果");
                        }
                        break;
                    }

                    KeyValuePair<string, string> current = dirStack.Pop();
                    IssueRecord enumError;
                    IEnumerable<EnumeratedEntry> entries = _enumerator.EnumerateDirectory(current.Key, current.Value, out enumError);

                    lock (ledgerLock)
                    {
                        ledger.RecordDirectoryScanned(current.Key);
                        if (enumError != null)
                        {
                            ledger.RecordSkippedDirectory(current.Key, enumError.Reason, enumError.ErrorCode, enumError.Message);
                            if (enumError.Reason == "accessDenied")
                            {
                                hadAccessIssues = true;
                            }
                        }
                    }

                    if (entries != null)
                    {
                        foreach (EnumeratedEntry entry in entries)
                        {
                            if (cancellationToken.IsCancellationRequested || budgetReached)
                            {
                                break;
                            }

                            if (entry.IsDirectory)
                            {
                                if (NativeMethods.IsReparsePoint(entry.Attributes))
                                {
                                    lock (ledgerLock)
                                    {
                                        ledger.RecordSkippedDirectory(entry.DisplayPath, "reparsePointSkipped", null, "跳过目录重解析点/联接/符号链接，防止循环或跨卷");
                                    }
                                    continue;
                                }
                                if (NativeMethods.IsCloudPlaceholder(entry.Attributes))
                                {
                                    lock (ledgerLock)
                                    {
                                        ledger.RecordSkippedDirectory(entry.DisplayPath, "cloudPlaceholderSkipped", null, "跳过云端占位目录，禁止触发按需召回");
                                    }
                                    continue;
                                }
                                dirStack.Push(new KeyValuePair<string, string>(entry.DisplayPath, entry.InternalPath));
                            }
                            else
                            {
                                if (NativeMethods.IsCloudPlaceholder(entry.Attributes))
                                {
                                    lock (ledgerLock)
                                    {
                                        ledger.RecordFile(entry, new FileMetadataResult
                                        {
                                            Success = false,
                                            LogicalBytes = entry.LogicalBytesHint,
                                            IsCloudPlaceholder = true,
                                            ErrorReason = "cloudPlaceholderSkipped"
                                        });
                                    }
                                    continue;
                                }
                                if (NativeMethods.IsReparsePoint(entry.Attributes))
                                {
                                    lock (ledgerLock)
                                    {
                                        ledger.RecordFile(entry, new FileMetadataResult
                                        {
                                            Success = false,
                                            LogicalBytes = entry.LogicalBytesHint,
                                            ErrorReason = "reparsePointSkipped"
                                        });
                                    }
                                    continue;
                                }
                                fileQueue.Add(entry);
                            }
                        }
                    }

                    if (onProgress != null && (DateTime.UtcNow - lastProgress).TotalSeconds >= 1.0)
                    {
                        lastProgress = DateTime.UtcNow;
                        lock (ledgerLock)
                        {
                            onProgress(new ScanProgress
                            {
                                Stage = "扫描目录",
                                FilesScanned = ledger.ScannedPaths,
                                DirectoriesScanned = ledger.DirectoriesScanned,
                                SkippedCount = ledger.SkippedDirectories + ledger.UnmeasurableCount,
                                ElapsedSeconds = sw.Elapsed.TotalSeconds
                            });
                        }
                    }
                }
            }
            finally
            {
                fileQueue.CompleteAdding();
                Task.WaitAll(consumerTasks);
                fileQueue.Dispose();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return RunStatus.Cancelled;
            }
            if (budgetReached || hadAccessIssues)
            {
                return RunStatus.Partial;
            }
            return RunStatus.Completed;
        }

        private bool CheckWorkingSetExceeded()
        {
            if (_budget.MaxWorkingSetBytes <= 0)
            {
                return false;
            }
            try
            {
                using (Process proc = Process.GetCurrentProcess())
                {
                    return proc.WorkingSet64 > _budget.MaxWorkingSetBytes;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
