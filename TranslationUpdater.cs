namespace LBEE_TranslationPatch
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Security.Cryptography;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    internal enum UpdaterState
    {
        Checking,
        NoUpdates,
        Downloading,
        Completed,
        Failed,
        Cancelled
    }

    internal sealed class TranslationUpdater : IDisposable
    {
        private const string RepoOwner = "Jack-Myth";
        private const string RepoName = "LBEE_TranslationPatch";
        private const string RepoBranch = "main";

        private static readonly string GitHubTreeApiUrl =
            $"https://api.github.com/repos/{RepoOwner}/{RepoName}/git/trees/{RepoBranch}?recursive=1";
        private static readonly string GhProxyTreeApiUrl =
            $"https://gh-proxy.com/{GitHubTreeApiUrl}";

        private static readonly string JsDelivrCdnBaseUrl =
            $"https://cdn.jsdelivr.net/gh/{RepoOwner}/{RepoName}@{RepoBranch}/";
        private static readonly string GitHubRawBaseUrl =
            $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/{RepoBranch}/";
        private static readonly string GhProxyRawBaseUrl =
            $"https://gh-proxy.com/{GitHubRawBaseUrl}";

        private sealed record RemoteFileEntry(
            string RepoPath,
            string RelativeOsPath,
            bool IsTextMapping,
            string ExpectedSha1);

        private readonly string _localTextMappingPath;
        private readonly string _localImageMappingPath;
        private readonly string _latestTextMappingPath;
        private readonly string _latestImageMappingPath;

        private readonly HttpClient _httpClient;
        private readonly CancellationTokenSource _cts = new();

        private readonly List<RemoteFileEntry> _unchangedFiles = new();
        private readonly ConcurrentDictionary<string, (RemoteFileEntry Entry, byte[] Content)> _updatedFilesInMemory = new();

        private readonly TaskCompletionSource<bool> _checkFinishedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _backgroundTask;

        private volatile UpdaterState _state = UpdaterState.Checking;
        private int _totalToDownload;
        private int _completedCount;
        private volatile string _currentFileName = string.Empty;

        public UpdaterState State => _state;
        public bool HasUpdates { get; private set; }
        public int TotalToDownload => Volatile.Read(ref _totalToDownload);
        public int CompletedCount => Volatile.Read(ref _completedCount);
        public string CurrentFileName => _currentFileName;
        public string LatestTextMappingPath => _latestTextMappingPath;
        public string LatestImageMappingPath => _latestImageMappingPath;

        public TranslationUpdater(string localTextMappingPath, string localImageMappingPath, string tmpPath)
        {
            _localTextMappingPath = localTextMappingPath;
            _localImageMappingPath = localImageMappingPath;
            _latestTextMappingPath = Path.Combine(tmpPath, "TextMapping.Latest");
            _latestImageMappingPath = Path.Combine(tmpPath, "ImageMapping.Latest");

            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LBEE_TranslationPatch/1.0");
        }

        public void StartBackgroundCheckAndDownload()
        {
            _backgroundTask = Task.Run(() => RunAsync(_cts.Token));
        }

        public bool WaitForCheckResult(TimeSpan timeout)
        {
            try
            {
                return _checkFinishedTcs.Task.Wait(timeout);
            }
            catch
            {
                return false;
            }
        }

        public void WaitForCompletion()
        {
            try
            {
                _backgroundTask?.Wait();
            }
            catch
            {
                // 错误状态已由 RunAsync 记录到 _state
            }
        }

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }
        }

        public void ApplyToDisk()
        {
            if (_state != UpdaterState.Completed)
            {
                throw new InvalidOperationException("翻译更新尚未下载完成，无法写入磁盘。");
            }

            RecreateDirectory(_latestTextMappingPath);
            RecreateDirectory(_latestImageMappingPath);

            // 1. 没变化的文件直接从本地复制
            foreach (var entry in _unchangedFiles)
            {
                string srcPath = GetLocalSourcePath(entry);
                string dstPath = GetLatestTargetPath(entry);
                string? dstDir = Path.GetDirectoryName(dstPath);
                if (!string.IsNullOrEmpty(dstDir))
                {
                    Directory.CreateDirectory(dstDir);
                }
                File.Copy(srcPath, dstPath, true);
            }

            // 2. 内存中的新文件一口气写入硬盘
            foreach (var item in _updatedFilesInMemory.Values)
            {
                string dstPath = GetLatestTargetPath(item.Entry);
                string? dstDir = Path.GetDirectoryName(dstPath);
                if (!string.IsNullOrEmpty(dstDir))
                {
                    Directory.CreateDirectory(dstDir);
                }
                File.WriteAllBytes(dstPath, item.Content);
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                var remoteFiles = await FetchRemoteFileListAsync(ct);
                if (remoteFiles.Count == 0)
                {
                    _state = UpdaterState.Failed;
                    _checkFinishedTcs.TrySetResult(false);
                    return;
                }

                var filesToDownload = new List<RemoteFileEntry>();

                foreach (var entry in remoteFiles)
                {
                    ct.ThrowIfCancellationRequested();

                    string localPath = GetLocalSourcePath(entry);
                    if (File.Exists(localPath))
                    {
                        byte[] localBytes = await File.ReadAllBytesAsync(localPath, ct);
                        if (MatchesGitBlobSha1(localBytes, entry.ExpectedSha1, entry.IsTextMapping))
                        {
                            _unchangedFiles.Add(entry);
                            continue;
                        }
                    }

                    // 与本地文件不一致或本地缺失 -> 说明存在翻译更新
                    HasUpdates = true;

                    // 下载前先用获取到的 Hash 扫一遍本地已下载的 .Latest 缓存，对得上则复用，不对劲则重新下载
                    string cachedLatestPath = GetLatestTargetPath(entry);
                    if (File.Exists(cachedLatestPath))
                    {
                        byte[] cachedBytes = await File.ReadAllBytesAsync(cachedLatestPath, ct);
                        if (MatchesGitBlobSha1(cachedBytes, entry.ExpectedSha1, entry.IsTextMapping))
                        {
                            _updatedFilesInMemory[entry.RepoPath] = (entry, cachedBytes);
                            continue;
                        }
                    }

                    filesToDownload.Add(entry);
                }

                if (!HasUpdates)
                {
                    _state = UpdaterState.NoUpdates;
                    _checkFinishedTcs.TrySetResult(true);
                    return;
                }

                Volatile.Write(ref _totalToDownload, filesToDownload.Count);

                if (filesToDownload.Count == 0)
                {
                    _state = UpdaterState.Completed;
                    _checkFinishedTcs.TrySetResult(true);
                    return;
                }

                _state = UpdaterState.Downloading;
                _checkFinishedTcs.TrySetResult(true);

                using var semaphore = new SemaphoreSlim(4);
                var downloadTasks = new List<Task>(filesToDownload.Count);

                foreach (var entry in filesToDownload)
                {
                    downloadTasks.Add(Task.Run(async () =>
                    {
                        await semaphore.WaitAsync(ct);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            string displayName = Path.GetFileName(entry.RelativeOsPath);
                            _currentFileName = displayName;

                            byte[] content = await DownloadFileWithFallbackAsync(entry, ct);
                            _updatedFilesInMemory[entry.RepoPath] = (entry, content);

                            _currentFileName = displayName;
                            Interlocked.Increment(ref _completedCount);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }, ct));
                }

                await Task.WhenAll(downloadTasks);
                _state = UpdaterState.Completed;
            }
            catch (OperationCanceledException)
            {
                _state = UpdaterState.Cancelled;
                _checkFinishedTcs.TrySetResult(false);
            }
            catch
            {
                _state = UpdaterState.Failed;
                _checkFinishedTcs.TrySetResult(false);
            }
        }

        private async Task<List<RemoteFileEntry>> FetchRemoteFileListAsync(CancellationToken ct)
        {
            // 两层获取：优先直连 api.github.com，失败则通过 gh-proxy.com 透传
            string[] apiUrls = [GitHubTreeApiUrl, GhProxyTreeApiUrl];
            TimeSpan[] timeouts = [TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10)];

            for (int i = 0; i < apiUrls.Length; i++)
            {
                try
                {
                    using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    apiCts.CancelAfter(timeouts[i]);
                    var files = await FetchFromTreeApiAsync(apiUrls[i], apiCts.Token);
                    if (files.Count > 0)
                    {
                        return files;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 尝试下一层源
                }
            }

            return new List<RemoteFileEntry>();
        }

        private async Task<List<RemoteFileEntry>> FetchFromTreeApiAsync(string treeApiUrl, CancellationToken ct)
        {
            using var response = await _httpClient.GetAsync(treeApiUrl, ct);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

            var result = new List<RemoteFileEntry>();
            if (!doc.RootElement.TryGetProperty("tree", out var treeElement) ||
                treeElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in treeElement.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeProp) || typeProp.GetString() != "blob")
                {
                    continue;
                }

                string? repoPath = item.TryGetProperty("path", out var pathProp) ? pathProp.GetString() : null;
                string? sha = item.TryGetProperty("sha", out var shaProp) ? shaProp.GetString() : null;
                if (string.IsNullOrEmpty(repoPath) || string.IsNullOrEmpty(sha))
                {
                    continue;
                }

                var entry = TryCreateFilteredEntry(repoPath, sha);
                if (entry != null)
                {
                    result.Add(entry);
                }
            }

            return result;
        }

        private RemoteFileEntry? TryCreateFilteredEntry(string repoPath, string expectedSha1)
        {
            const string textPrefix = "TextMapping/";
            const string imagePrefix = "ImageMapping/";

            if (repoPath.StartsWith(textPrefix, StringComparison.Ordinal))
            {
                // TextMapping 只下载 json 文件
                if (!repoPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string relativePath = repoPath[textPrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
                {
                    return null;
                }

                return new RemoteFileEntry(repoPath, relativePath, true, expectedSha1);
            }

            if (repoPath.StartsWith(imagePrefix, StringComparison.Ordinal))
            {
                string relativePath = repoPath[imagePrefix.Length..].Replace('/', Path.DirectorySeparatorChar);
                if (string.IsNullOrEmpty(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
                {
                    return null;
                }

                // ImageMapping 仅当本地文件存在时才检查并下载
                string localFile = Path.Combine(_localImageMappingPath, relativePath);
                if (!File.Exists(localFile))
                {
                    return null;
                }

                return new RemoteFileEntry(repoPath, relativePath, false, expectedSha1);
            }

            return null;
        }

        private async Task<byte[]> DownloadFileWithFallbackAsync(RemoteFileEntry entry, CancellationToken ct)
        {
            string escapedPath = EscapeRepoPath(entry.RepoPath);
            // 优先通过 jsDelivr 下载；若失败或命中 CDN 旧缓存导致 SHA-1 不匹配，则回退到 raw.githubusercontent.com / gh-proxy.com
            string[] candidateUrls =
            [
                JsDelivrCdnBaseUrl + escapedPath,
                GitHubRawBaseUrl + escapedPath,
                GhProxyRawBaseUrl + escapedPath
            ];

            Exception? lastException = null;

            foreach (var url in candidateUrls)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var response = await _httpClient.GetAsync(url, ct);
                        response.EnsureSuccessStatusCode();
                        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);

                        if (MatchesGitBlobSha1(bytes, entry.ExpectedSha1, isTextFile: false))
                        {
                            return bytes;
                        }

                        // 若哈希不匹配（例如 jsDelivr 缓存尚未刷新），无需在同源重试，直接切换下一个源
                        lastException = new InvalidDataException($"文件哈希校验失败: {entry.RepoPath}");
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastException = ex;
                    }
                }
            }

            throw lastException ?? new IOException($"无法下载文件: {entry.RepoPath}");
        }

        private string GetLocalSourcePath(RemoteFileEntry entry)
        {
            return Path.Combine(entry.IsTextMapping ? _localTextMappingPath : _localImageMappingPath, entry.RelativeOsPath);
        }

        private string GetLatestTargetPath(RemoteFileEntry entry)
        {
            return Path.Combine(entry.IsTextMapping ? _latestTextMappingPath : _latestImageMappingPath, entry.RelativeOsPath);
        }

        private static string EscapeRepoPath(string repoPath)
        {
            return string.Join('/', repoPath.Split('/').Select(Uri.EscapeDataString));
        }

        private static void RecreateDirectory(string path)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
            Directory.CreateDirectory(path);
        }

        private static bool MatchesGitBlobSha1(byte[] data, string expectedSha1, bool isTextFile)
        {
            if (string.Equals(ComputeGitBlobSha1Hex(data), expectedSha1, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (isTextFile)
            {
                // 兼容 Windows 换行符 (CRLF -> LF) 以及可能的 UTF-8 BOM
                byte[] normalized = NormalizeTextToLfNoBom(data);
                if (!ReferenceEquals(normalized, data) &&
                    string.Equals(ComputeGitBlobSha1Hex(normalized), expectedSha1, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string ComputeGitBlobSha1Hex(byte[] data)
        {
            byte[] header = Encoding.ASCII.GetBytes($"blob {data.Length}\0");
            byte[] buffer = new byte[header.Length + data.Length];
            Buffer.BlockCopy(header, 0, buffer, 0, header.Length);
            Buffer.BlockCopy(data, 0, buffer, header.Length, data.Length);
            return Convert.ToHexString(SHA1.HashData(buffer)).ToLowerInvariant();
        }

        private static byte[] NormalizeTextToLfNoBom(byte[] data)
        {
            int start = 0;
            bool hasBom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
            if (hasBom)
            {
                start = 3;
            }

            bool hasCrLf = false;
            for (int i = start; i < data.Length - 1; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n')
                {
                    hasCrLf = true;
                    break;
                }
            }

            if (!hasBom && !hasCrLf)
            {
                return data;
            }

            var output = new List<byte>(data.Length - start);
            for (int i = start; i < data.Length; i++)
            {
                if (data[i] == '\r' && i + 1 < data.Length && data[i + 1] == '\n')
                {
                    continue;
                }
                output.Add(data[i]);
            }

            return output.ToArray();
        }

        public void Dispose()
        {
            Cancel();
            _httpClient.Dispose();
            _cts.Dispose();
        }
    }
}
