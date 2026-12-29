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

            ProcessPriorityClass? originalPriority = null;
            try
            {
                using (Process proc = Process.GetCurrentProcess())
                {
                    originalPriority = proc.PriorityClass;
                    proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
            }
            catch
            {
                originalPriority = null;
            }

            // Bounded queue keeps memory predictable while parallelizing metadata queries.
            BlockingCollection<EnumeratedEntry> fileQueue = new BlockingCollection<EnumeratedEntry>(workers * 256);
            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            object ledgerLock = new object();
            int budgetReachedFlag = 0;
            bool hadAccessIssues = false;

            Task[] consumerTasks = new Task[workers];
            for (int i = 0; i < workers; i++)
            {
                consumerTasks[i] = Task.Factory.StartNew(() =>
                {
                    try
                    {
                        foreach (EnumeratedEntry item in fileQueue.GetConsumingEnumerable())
                        {
                            if (linkedCts.Token.IsCancellationRequested || Thread.VolatileRead(ref budgetReachedFlag) != 0)
                            {
                                continue;
                            }

                            try
                            {
                                FileMetadataResult meta = _metadata.Query(item);
                                lock (ledgerLock)
                                {
                                    if (_budget.MaxObjectsForTesting.HasValue && ledger.Objects.Count >= _budget.MaxObjectsForTesting.Value)
                                    {
                                        if (Interlocked.Exchange(ref budgetReachedFlag, 1) == 0)
                                        {
                                            ledger.BudgetTruncated = true;
                                            ledger.TruncationNotes.Add("达到测试对象预算上限，停止采集并输出部分结果");
                                            linkedCts.Cancel();
                                        }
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
                            catch (Exception ex)
                            {
                                lock (ledgerLock)
                                {
                                    ledger.RecordWorkerException(item == null ? string.Empty : item.DisplayPath, ex.Message);
                                }
                            }
                        }
                    }
                    catch (Exception fatalEx)
                    {
                        lock (ledgerLock)
                        {
                            ledger.RecordWorkerException(rootNorm, "工作线程异常退出: " + fatalEx.Message);
                        }
                        try { linkedCts.Cancel(); } catch { }
                    }
                });
            }

            Stack<KeyValuePair<string, string>> dirStack = new Stack<KeyValuePair<string, string>>();
            dirStack.Push(new KeyValuePair<string, string>(rootNorm, rootInternal));
            IStreamingFileEnumerator streamingEnumerator = _enumerator as IStreamingFileEnumerator;
            int entriesSinceBudgetCheck = 0;

            Func<EnumeratedEntry, bool> handleEntry = delegate(EnumeratedEntry entry)
            {
                if (cancellationToken.IsCancellationRequested || linkedCts.Token.IsCancellationRequested || Thread.VolatileRead(ref budgetReachedFlag) != 0)
                {
                    return false;
                }

                entriesSinceBudgetCheck++;
                if (entriesSinceBudgetCheck >= 512)
                {
                    entriesSinceBudgetCheck = 0;
                    if (CheckWorkingSetExceeded())
                    {
                        lock (ledgerLock)
                        {
                            if (Interlocked.Exchange(ref budgetReachedFlag, 1) == 0)
                            {
                                ledger.BudgetTruncated = true;
                                ledger.TruncationNotes.Add("进程工作集达到预算上限，提前停止目录枚举并保留已采集部分结果");
                            }
                        }
                        try { linkedCts.Cancel(); } catch { }
                        return false;
                    }
                }

                if (entry.IsDirectory)
                {
                    if (NativeMethods.IsReparsePoint(entry.Attributes))
                    {
                        lock (ledgerLock)
                        {
                            ledger.RecordSkippedDirectory(entry.DisplayPath, "reparsePointSkipped", null, "跳过目录重解析点/联接/符号链接，防止循环或跨卷");
                        }
                        return true;
                    }
                    if (NativeMethods.IsCloudPlaceholder(entry.Attributes))
                    {
                        lock (ledgerLock)
                        {
                            ledger.RecordSkippedDirectory(entry.DisplayPath, "cloudPlaceholderSkipped", null, "跳过云端占位目录，禁止触发按需召回");
                        }
                        return true;
                    }
                    dirStack.Push(new KeyValuePair<string, string>(entry.DisplayPath, entry.InternalPath));
                    return true;
                }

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
                    return true;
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
                    return true;
                }

                try
                {
                    fileQueue.Add(entry, linkedCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                return true;
            };

            try
            {
                while (dirStack.Count > 0)
                {
                    if (cancellationToken.IsCancellationRequested || linkedCts.Token.IsCancellationRequested)
                    {
                        break;
                    }

                    if (Thread.VolatileRead(ref budgetReachedFlag) != 0 || CheckWorkingSetExceeded())
                    {
                        lock (ledgerLock)
                        {
                            if (Interlocked.Exchange(ref budgetReachedFlag, 1) == 0)
                            {
                                ledger.BudgetTruncated = true;
                                ledger.TruncationNotes.Add("进程工作集达到预算上限，提前停止目录枚举并保留已采集部分结果");
                            }
                        }
                        break;
                    }

                    KeyValuePair<string, string> current = dirStack.Pop();
                    lock (ledgerLock)
                    {
                        ledger.RecordDirectoryScanned(current.Key);
                    }

                    IssueRecord enumError = null;
                    if (streamingEnumerator != null)
                    {
                        enumError = streamingEnumerator.EnumerateDirectoryStreaming(current.Key, current.Value, handleEntry);
                    }
                    else
                    {
                        IEnumerable<EnumeratedEntry> entries = _enumerator.EnumerateDirectory(current.Key, current.Value, out enumError);
                        if (entries != null)
                        {
                            foreach (EnumeratedEntry entry in entries)
                            {
                                if (!handleEntry(entry))
                                {
                                    break;
                                }
                            }
                        }
                    }

                    if (enumError != null)
                    {
                        lock (ledgerLock)
                        {
                            ledger.RecordSkippedDirectory(current.Key, enumError.Reason, enumError.ErrorCode, enumError.Message);
                            if (enumError.Reason == "accessDenied")
                            {
                                hadAccessIssues = true;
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
                try { Task.WaitAll(consumerTasks); } catch { }
                fileQueue.Dispose();
                linkedCts.Dispose();
                if (originalPriority.HasValue)
                {
                    try
                    {
                        using (Process proc = Process.GetCurrentProcess())
                        {
                            proc.PriorityClass = originalPriority.Value;
                        }
                    }
                    catch { }
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return RunStatus.Cancelled;
            }
            if (Thread.VolatileRead(ref budgetReachedFlag) != 0 || hadAccessIssues)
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
