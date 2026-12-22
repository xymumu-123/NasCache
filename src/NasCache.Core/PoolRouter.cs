using System.Runtime.InteropServices;

namespace NasCache.Core;

public enum PoolError
{
    None,
    NotFound,
    PathNotFound,
    AccessDenied,
    DiskFull,
    BackendOffline,
    AlreadyExists,
    DirectoryNotEmpty,
    InvalidPath,
    Sharing,
    Io,
    NotSupported,
}

public sealed class PoolException : Exception
{
    public PoolException(PoolError error, string message, Exception? inner = null) : base(message, inner) => Error = error;

    public PoolError Error { get; }
}

/// <summary>一个后端的运行时状态。</summary>
public sealed class BackendRuntime
{
    public required BackendOptions Options { get; init; }
    public required CacheOptions CacheOptions { get; init; }
    public required CacheEngine Engine { get; init; }
    public required string Root { get; init; }

    public string Id => Options.Id;
    public bool Online { get; internal set; }
    public bool Degraded { get; internal set; }

    /// <summary>当前有一次探测已经超过超时窗口还没返回（后端可能只是慢，也可能已经没了）。</summary>
    public bool ProbeTimedOut { get; internal set; }

    public long FreeBytes { get; internal set; }
    public long TotalBytes { get; internal set; }
    public int ConsecutiveFailures { get; internal set; }
    public long OfflineSinceUtcTicks { get; internal set; }

    public long CachedBytes => Engine.CachedBytes + Engine.CachedChunkBytes;
}

public sealed record ResolvedFile(string RelativePath, BackendRuntime Backend, string PhysicalPath, FileRecord Record);

public sealed record PoolEntry(string Name, bool IsDirectory, long Length, long LastWriteUtcTicks);

public sealed record BackendStateChange(string BackendId, bool Online, long FreeBytes, long TotalBytes);

/// <summary>
/// 多路径聚合的路由层：索引决定文件归属，后端只承载实体。
/// 缓存按后端隔离（每个后端一个 CacheEngine），共用缓存根目录。
/// </summary>
public sealed class PoolRouter : IDisposable
{
    public const long DefaultReserveBytes = Placement.MinimumReserveBytes;

    private readonly PoolOptions _options;
    private readonly Log _log;
    private readonly PoolIndex _index;
    private readonly Dictionary<string, BackendRuntime> _backends = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();
    private readonly Dictionary<string, HashSet<string>> _pendingCleanup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, bool>? _probe;
    private readonly Func<string, (long Free, long Total)>? _spaceQuery;
    private readonly object _sync = new();

    // 探测串行化：同一个后端同时最多一个探测在飞，永不叠加。
    // 之前用定时器直接调 ProbeAll()，而 SMB 主机不可达时 Directory.Exists 能阻塞几分钟，
    // 于是每 1 秒都新起一次探测全部堵在那里（实测单次 312 秒），既判定不出离线，
    // 又把线程池拖满。现在由一个专用线程轮询，慢的探测只占它自己那一个 Task。
    private readonly object _probeSync = new();
    private readonly Dictionary<string, ProbeFlight> _flights = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualResetEventSlim _probeStop = new(false);
    private Thread? _probeThread;
    private ProfileRecorder? _profile;
    private bool _disposed;

    private sealed class ProbeFlight
    {
        public required Task<ProbeResult> Task { get; init; }
        public long StartedUtcTicks { get; init; }
    }

    private readonly record struct ProbeResult(bool Ok, long Free, long Total);

    public PoolRouter(PoolOptions options, Log log, Func<string, bool>? probe = null,
        Func<string, (long Free, long Total)>? spaceQuery = null)
    {
        _options = options;
        _options.Normalize();
        _log = log;
        _probe = probe;
        _spaceQuery = spaceQuery;
        _index = new PoolIndex(_options.MetadataRoot);
    }

    public PoolOptions Options => _options;
    public PoolIndex Index => _index;
    public IReadOnlyList<BackendRuntime> Backends => _order.Select(id => _backends[id]).ToList();

    /// <summary>池级访问画像（统一一份数据，跨后端；不参与淘汰与预热）。</summary>
    public ProfileRecorder? Profile => _profile;

    public string ProfileDirectory => Path.Combine(_options.CacheRoot, "profiles", "v1");

    public event Action<BackendStateChange>? BackendStateChanged;

    public void Initialize()
    {
        Directory.CreateDirectory(_options.CacheRoot);

        foreach (var backend in _options.Backends)
        {
            var cacheOptions = _options.CreateBackendCacheOptions(backend);
            var engine = new CacheEngine(cacheOptions, _log);
            engine.Initialize();

            var runtime = new BackendRuntime
            {
                Options = backend,
                CacheOptions = cacheOptions,
                Engine = engine,
                Root = backend.Path.TrimEnd('\\'),
                Online = true,
            };
            _backends[backend.Id] = runtime;
            _order.Add(backend.Id);
        }

        _index.Load();
        var load = _index.LastLoadStats;
        _log.Info($"索引回放：{load.Records} 条记录，{load.ReplayMs} ms" +
                  (load.Compacted ? $"（另有压缩 {load.CompactMs} ms）" : "（已是压缩快照，跳过压缩）"));

        // 索引必须与当前后端配置对账。后端集合变了、或者同一个 Id 换了根路径，
        // 索引里的旧记录就不再成立——否则会把上一个路径的文件显示到新路径下面。
        // 不一致时只重置索引元数据（不碰后端任何文件），由后台补齐从后端实际内容重建。
        // 挂载本身依然不扫描，耗时不随文件数增长。
        var desired = _order.Select(id => (Id: id, Root: _backends[id].Root)).ToList();
        if (!_index.BackendsMatch(desired))
        {
            var known = _index.KnownBackendIds();
            _index.ResetForBackends(desired);
            _log.Warn(known.Count == 0
                ? "首次建立索引绑定，索引将在后台补齐。"
                : $"后端配置与索引不一致（索引里是 {string.Join("、", known)}），已重置索引并将在后台重建。");
        }

        // 挂载不再扫描后端：索引缺失的部分由后台补齐，前台按需枚举单个目录。
        // 这样挂载耗时与文件数、目录数都无关，SMB 上也不会卡住界面。

        // 只提示、不自动删：后端 Id 由路径派生，改过路径或删过后端的旧缓存目录永远无主。
        // 自动删对多套配置共用一个缓存根的场景有风险，交给显式的 prune。
        var orphans = CacheRootPruner.CountOrphans(_options.CacheRoot, _order);
        if (orphans > 0)
            _log.Info($"缓存目录里有 {orphans} 个已不属于当前后端的子目录，可用 `nascache prune` 查看并清理。");

        // 访问画像：开启或磁盘上已有旧数据时加载（关闭开关后仍可查看/清空历史数据）
        var profileOptions = _options.Cache.Profile;
        var profileStore = new ProfileStore(ProfileDirectory, _log);
        if (profileOptions.Enabled || File.Exists(profileStore.FilePath))
        {
            _profile = new ProfileRecorder(profileOptions, ProfileDirectory, _log, _options.Cache.BlockSizeKb);
            _profile.Initialize();
            _profile.StartMaintenance();
        }

        // 首次探测不能阻塞挂载：只等一个很小的预算（本地盘/移动硬盘通常几毫秒就带回容量读数），
        // SMB 不可达时不在这里等——实测这种探测能阻塞几分钟，等它等于把挂载卡死。
        ProbeRound(waitForCompletion: true, waitBudgetMs: InitialProbeBudgetMs);
        StartProbeLoop();
    }

    /// <summary>挂载时给首轮探测的等待预算。只够本地盘返回，不够任何网络超时。</summary>
    private const int InitialProbeBudgetMs = 300;

    // ---------- 健康探测 ----------

    /// <summary>显式重建索引（维护操作）。会清空索引并全量重扫，不要在挂载路径上调用。</summary>
    public void RebuildIndex(CancellationToken cancellationToken = default, IProgress<FillProgress>? progress = null)
    {
        var backends = _order.Select(id => (_backends[id].Id, _backends[id].Root)).ToList();
        _index.FillFromDisk(backends, _options.Exclusions.ToList(), cancellationToken, progress, reset: true);
        _log.Info($"索引已从后端重建：{_index.DirectoryCount} 个目录，{_index.FileCount} 个文件");
    }

    /// <summary>把索引里尚未枚举的「后端 × 目录」在后台补齐。可取消、可续扫。</summary>
    public int FillMissing(CancellationToken cancellationToken = default, IProgress<FillProgress>? progress = null)
    {
        var backends = _order.Select(id => (_backends[id].Id, _backends[id].Root)).ToList();
        var batches = _index.FillFromDisk(backends, _options.Exclusions.ToList(), cancellationToken, progress);
        _log.Info($"索引补齐完成：{_index.DirectoryCount} 个目录（{batches} 批），共 {_index.FileCount} 个文件");
        return batches;
    }

    /// <summary>
    /// 清理缓存根下属于已移除后端（或旧路径）的缓存子目录。
    /// 只删「后端 Id 形状且不在当前后端列表里」的目录，默认 dry-run。
    /// </summary>
    public PruneResult PruneOrphanCacheDirectories(bool dryRun = true) =>
        CacheRootPruner.Prune(_options.CacheRoot, _order, dryRun, _log.Info);

    /// <summary>索引里还有多少「后端 × 目录」没有枚举过。</summary>
    public int CountMissing()
    {
        var missing = 0;
        foreach (var id in _order)
        {
            foreach (var dir in _index.Directories)
            {
                if (!_index.IsEnumerated(id, dir)) missing++;
            }
        }
        return missing;
    }

    /// <summary>
    /// 按需枚举一个目录：只枚举还没扫过的在线后端，每个目录至少一次往返。
    /// 重复调用会被去重，失败（权限/掉线）不标记，下次访问再试。
    /// </summary>
    public void EnsureEnumerated(string? relativeDir)
    {
        var rel = ToRelative(relativeDir);
        if (rel.Length > 0 && !_index.ContainsDirectory(rel)) return;

        List<BackendRuntime>? pending = null;
        foreach (var id in _order)
        {
            var runtime = _backends[id];
            if (!runtime.Online) continue;
            if (_index.IsEnumerated(runtime.Id, rel)) continue;
            (pending ??= new List<BackendRuntime>()).Add(runtime);
        }

        if (pending == null) return;

        foreach (var runtime in pending)
        {
            if (_index.IsEnumerated(runtime.Id, rel)) continue;
            var id = runtime.Id;
            EnsureOnce(id + "|" + rel, () => _index.ScanDirectory(id, runtime.Root, rel, _options.Exclusions));
        }
    }

    /// <summary>目录是否已知（未知时先逐级枚举父目录，把目录登记进索引）。</summary>
    public bool EnsureDirectoryKnown(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0)
        {
            EnsureEnumerated(string.Empty);
            return true;
        }

        EnsurePathEnumerated(rel);
        return _index.ContainsDirectory(rel);
    }

    /// <summary>
    /// 从根开始逐级枚举到目标目录：索引里可能有中间层还没登记，
    /// 只枚举最后一层是发现不了它们的。已知且都已枚举时走快速路径。
    /// </summary>
    public void EnsurePathEnumerated(string? relativeDir)
    {
        var key = ToRelative(relativeDir);
        if (key.Length == 0)
        {
            EnsureEnumerated(string.Empty);
            return;
        }

        if (_index.ContainsDirectory(key) && AllBackendsEnumerated(key)) return;

        // 根目录必须先枚举，否则第一级子目录根本不在索引里。
        EnsureEnumerated(string.Empty);

        var current = string.Empty;
        foreach (var segment in key.Split('\\'))
        {
            current = current.Length == 0 ? segment : current + "\\" + segment;
            if (!_index.ContainsDirectory(current)) return;
            EnsureEnumerated(current);
        }
    }

    private bool AllBackendsEnumerated(string relativeDir)
    {
        foreach (var id in _order)
        {
            var runtime = _backends[id];
            if (!runtime.Online) continue;
            if (!_index.IsEnumerated(runtime.Id, relativeDir)) return false;
        }
        return true;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<bool>> _enumerating =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>同一个「后端 × 目录」同时只允许一个线程去枚举，其余等待同一结果。</summary>
    private void EnsureOnce(string key, Func<bool> action)
    {
        var lazy = _enumerating.GetOrAdd(key, _ => new Lazy<bool>(action, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            _ = lazy.Value;
        }
        catch
        {
            // 枚举抛异常：不标记该目录，下次访问再试
        }
        finally
        {
            _enumerating.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 同步探测一轮：用于测试与手动检查。等待时最多等一个超时窗口，绝不无限等。
    /// 后台探测走 <see cref="ProbeRound"/> 的非阻塞路径。
    /// </summary>
    public void ProbeAll() => ProbeRound(waitForCompletion: true);

    private int EffectiveProbeTimeoutMs
    {
        get
        {
            var interval = Math.Max(200, _options.ProbeIntervalMs);
            return _options.ProbeTimeoutMs > 0
                ? Math.Max(_options.ProbeTimeoutMs, interval)
                : Math.Max(interval, 1000);
        }
    }

    private void StartProbeLoop()
    {
        _probeThread = new Thread(ProbeLoop)
        {
            IsBackground = true,
            Name = "nascache-probe",
        };
        _probeThread.Start();
    }

    private void ProbeLoop()
    {
        var interval = Math.Max(200, _options.ProbeIntervalMs);
        while (!_disposed)
        {
            try
            {
                ProbeRound(waitForCompletion: false);
            }
            catch (Exception ex)
            {
                // 探测线程不能因为一次异常就退出，否则离线检测静默失效。
                _log.Debug($"探测轮次异常：{ex.Message}");
            }

            if (_probeStop.Wait(interval)) return;
        }
    }

    /// <summary>
    /// 探测一轮。<paramref name="waitForCompletion"/> 为 true 时等本次结果（最多一个超时窗口）；
    /// 为 false 时只登记结果或按超时记一次失败，不等待——后台线程用，保证慢探测不堆叠。
    /// </summary>
    private void ProbeRound(bool waitForCompletion, int? waitBudgetMs = null)
    {
        if (_disposed) return;

        var timeout = EffectiveProbeTimeoutMs;

        foreach (var id in _order)
        {
            if (_disposed) return;
            if (!_backends.TryGetValue(id, out var runtime)) continue;

            Task<ProbeResult>? flight;
            long started;
            var startedNow = false;

            lock (_probeSync)
            {
                if (_flights.TryGetValue(id, out var existing))
                {
                    flight = existing.Task;
                    started = existing.StartedUtcTicks;
                }
                else
                {
                    // 取字段的本地副本：探测可能在其他线程上跑很久，闭包里不直接碰实例状态。
                    var root = runtime.Root;
                    var probe = _probe;
                    var space = _spaceQuery;
                    var task = Task.Run(() => RunProbe(root, probe, space));
                    flight = task;
                    started = DateTime.UtcNow.Ticks;
                    _flights[id] = new ProbeFlight { Task = task, StartedUtcTicks = started };
                    startedNow = true;
                }
            }

            if (flight == null) continue;

            if (waitForCompletion && startedNow)
            {
                var budget = waitBudgetMs.HasValue ? Math.Min(waitBudgetMs.Value, timeout) : timeout;
                flight.Wait(Math.Max(0, budget));
            }

            if (flight.IsCompleted)
            {
                var result = flight.Status == TaskStatus.RanToCompletion
                    ? flight.Result
                    : new ProbeResult(false, 0, 0);
                lock (_probeSync) _flights.Remove(id);
                ApplyProbeResult(runtime, result);
                continue;
            }

            var elapsedMs = (DateTime.UtcNow.Ticks - started) / TimeSpan.TicksPerMillisecond;
            if (elapsedMs >= timeout)
            {
                // 还在飞但已超窗口：按一次失败记，让「离线」能在阈值内被判出来。
                // 不新建探测——同一后端同时只有一个在飞，这是不堆叠的关键。
                MarkTimedOut(runtime);
            }
        }
    }

    private ProbeResult RunProbe(string root, Func<string, bool>? probe, Func<string, (long Free, long Total)>? space)
    {
        bool ok;
        try
        {
            ok = probe?.Invoke(root) ?? Directory.Exists(root);
        }
        catch
        {
            ok = false;
        }

        if (!ok) return new ProbeResult(false, 0, 0);

        long free = 0, total = 0;
        try
        {
            var query = space?.Invoke(root) ?? VolumeInfo.Query(root);
            free = query.Free;
            total = query.Total;
        }
        catch
        {
            // 空间读不出来不影响「在线」这个判定，保留上一次读数。
        }

        return new ProbeResult(true, free, total);
    }

    private void ApplyProbeResult(BackendRuntime runtime, ProbeResult result)
    {
        if (result.Ok)
        {
            runtime.ConsecutiveFailures = 0;
            runtime.Degraded = false;
            runtime.ProbeTimedOut = false;
            if (result.Total > 0)
            {
                runtime.FreeBytes = result.Free;
                runtime.TotalBytes = result.Total;
            }

            if (!runtime.Online)
            {
                runtime.Online = true;
                runtime.OfflineSinceUtcTicks = 0;
                _log.Info($"后端已恢复：{runtime.Options.DisplayName}");
                lock (_sync) _offlineEmptyWarned.Clear();
                FlushPendingCleanup(runtime);
                Raise(runtime);
            }

            return;
        }

        MarkFailed(runtime);
    }

    private void MarkTimedOut(BackendRuntime runtime)
    {
        if (!runtime.ProbeTimedOut)
        {
            runtime.ProbeTimedOut = true;
            _log.Warn($"后端探测超时：{runtime.Options.DisplayName}" +
                      $"（超过 {EffectiveProbeTimeoutMs} ms 未返回，先按失败计，仍在等它返回）");
        }

        MarkFailed(runtime);
    }

    private void MarkFailed(BackendRuntime runtime)
    {
        // 探测可能长期卡住，失败次数只用于算离线阈值，封顶避免无限增长。
        if (runtime.ConsecutiveFailures < 10_000) runtime.ConsecutiveFailures++;
        runtime.Degraded = runtime.Online;

        var elapsed = runtime.ConsecutiveFailures * Math.Max(200, _options.ProbeIntervalMs);
        if (!runtime.Online || elapsed < _options.OfflineAfterMs) return;

        runtime.Online = false;
        runtime.OfflineSinceUtcTicks = DateTime.UtcNow.Ticks;
        _log.Warn(runtime.ProbeTimedOut
            ? $"后端离线：{runtime.Options.DisplayName}（探测超时，连续 {runtime.ConsecutiveFailures} 次未确认在线）"
            : $"后端离线：{runtime.Options.DisplayName}（连续 {runtime.ConsecutiveFailures} 次探测失败）");
        Raise(runtime);
    }

    private void Raise(BackendRuntime runtime) =>
        BackendStateChanged?.Invoke(new BackendStateChange(runtime.Id, runtime.Online, runtime.FreeBytes, runtime.TotalBytes));

    // ---------- 路径与查找 ----------

    public static string ToRelative(string? dokanPath) =>
        PoolIndex.Normalize((dokanPath ?? string.Empty).Replace('/', '\\').Trim('\\'));

    public ResolvedFile? Locate(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0) return null;
        var record = _index.TryGet(rel);
        if (record == null)
        {
            // 索引可能还没扫到这个目录：按需枚举父目录后再查一次。
            EnsurePathEnumerated(PoolIndex.ParentOf(rel));
            record = _index.TryGet(rel);
        }
        if (record == null) return null;
        if (!_backends.TryGetValue(record.BackendId, out var runtime)) return null;
        return new ResolvedFile(rel, runtime, Combine(runtime.Root, rel), record);
    }

    public static string Combine(string root, string relativePath) =>
        relativePath.Length == 0 ? root : Path.Combine(root, relativePath);

    private BackendRuntime RequireBackend(string id) =>
        _backends.TryGetValue(id, out var runtime)
            ? runtime
            : throw new PoolException(PoolError.NotFound, $"后端不存在：{id}");

    // ---------- 目录 ----------

    public bool DirectoryExists(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0) return true;
        if (_index.ContainsDirectory(rel)) return true;
        if (_index.TryGet(rel) != null) return false;
        EnsurePathEnumerated(PoolIndex.ParentOf(rel));
        return _index.ContainsDirectory(rel);
    }

    public IReadOnlyList<PoolEntry> List(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length > 0 && !_index.ContainsDirectory(rel))
        {
            EnsurePathEnumerated(PoolIndex.ParentOf(rel));
            if (!_index.ContainsDirectory(rel))
                throw new PoolException(PoolError.PathNotFound, $"目录不存在：{dokanPath}");
        }

        // 这个目录还没枚举过就现场枚举一次（每个在线后端一次往返），
        // 让用户浏览任何目录都不必等待全量扫描。
        EnsureEnumerated(rel);

        var result = new List<PoolEntry>();
        foreach (var name in _index.ListNames(rel))
        {
            var childRel = rel.Length == 0 ? name : rel + "\\" + name;
            if (_index.ContainsDirectory(childRel))
            {
                result.Add(new PoolEntry(name, true, 0, 0));
                continue;
            }

            var record = _index.TryGet(childRel);
            if (record == null) continue;
            result.Add(new PoolEntry(name, false, record.Length, record.LastWriteUtcTicks));
        }

        // 离线后端上「从未枚举过」的目录只能列出索引里已知的部分。空列表会被
        // 误当成「目录是空的」，所以明确说明一次（同一目录不重复刷日志）。
        if (result.Count == 0 && ShouldWarnOfflineEmpty(rel))
        {
            _log.Warn($"{(rel.Length == 0 ? "\\" : rel)} 在有后端离线时列不出内容：" +
                      "从未访问过的目录要等后端恢复后才会建立索引。");
        }

        return result;
    }

    private readonly HashSet<string> _offlineEmptyWarned = new(StringComparer.OrdinalIgnoreCase);

    private bool ShouldWarnOfflineEmpty(string relativeDir)
    {
        if (!_order.Any(id => !_backends[id].Online)) return false;
        lock (_sync) return _offlineEmptyWarned.Add(relativeDir);
    }

    public void CreateDirectory(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0) return;

        EnsurePathEnumerated(PoolIndex.ParentOf(rel));
        if (_index.TryGet(rel) != null)
            throw new PoolException(PoolError.AlreadyExists, $"同名文件已存在：{dokanPath}");
        _index.AddDirectory(rel);
    }

    public void DeleteDirectory(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0) throw new PoolException(PoolError.AccessDenied, "不能删除虚拟盘根目录。");
        if (!EnsureDirectoryKnown(rel))
            throw new PoolException(PoolError.PathNotFound, $"目录不存在：{dokanPath}");

        // 先补齐内容，否则「目录里有没有东西」只能看到索引里已有的一半。
        EnsureEnumerated(rel);

        // 目录里只剩文件在索引里登记，所以由索引判断是否为空。
        if (!_index.RemoveDirectory(rel))
            throw new PoolException(PoolError.DirectoryNotEmpty, $"目录非空：{dokanPath}");

        // 后端上可能残留自动补建的空目录，尽力清理，失败不影响语义。
        foreach (var id in _order)
        {
            var runtime = _backends[id];
            if (!runtime.Online) continue;
            try
            {
                var physical = Combine(runtime.Root, rel);
                if (Directory.Exists(physical) && !Directory.EnumerateFileSystemEntries(physical).Any())
                    Directory.Delete(physical);
            }
            catch
            {
                // 忽略
            }
        }
    }

    // ---------- 打开与读写 ----------

    public ICachedReadHandle OpenRead(string? dokanPath, string? processName = null, bool trackProfile = true)
    {
        var resolved = Locate(dokanPath)
                       ?? throw new PoolException(PoolError.NotFound, $"文件不存在：{dokanPath}");

        if (!resolved.Backend.Online && !resolved.Backend.CacheOptions.ServeStaleWhenBackendUnavailable)
            throw new PoolException(PoolError.BackendOffline, $"后端离线：{resolved.Backend.Options.DisplayName}");

        try
        {
            return resolved.Backend.Engine.OpenRead(resolved.RelativePath, resolved.PhysicalPath,
                trackProfile ? _profile : null, processName);
        }
        catch (FileNotFoundException ex)
        {
            throw new PoolException(PoolError.NotFound, ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw resolved.Backend.Online
                ? new PoolException(PoolError.Io, ex.Message, ex)
                : new PoolException(PoolError.BackendOffline, $"后端离线：{resolved.Backend.Options.DisplayName}", ex);
        }
    }

    /// <summary>
    /// 打开写入流。新建文件时按策略选后端（可跳过离线后端）；
    /// 已有文件只写回它所在的后端，后端离线则报错，绝不改道。
    /// </summary>
    public FileStream OpenWrite(string? dokanPath, FileMode mode, FileAccess access, FileShare share, FileOptions options)
    {
        var rel = ToRelative(dokanPath);
        if (rel.Length == 0) throw new PoolException(PoolError.AccessDenied, "不能写虚拟盘根目录。");

        var existing = _index.TryGet(rel);
        if (existing == null)
        {
            // 索引可能还没扫到这个目录。必须先补一次再决定「新建」，
            // 否则会把别的后端上已存在的同名文件当成新文件，造成两份副本。
            EnsurePathEnumerated(PoolIndex.ParentOf(rel));
            existing = _index.TryGet(rel);
        }

        if (existing != null)
        {
            var runtime = RequireBackend(existing.BackendId);
            if (runtime.Options.ReadOnly)
                throw new PoolException(PoolError.AccessDenied, $"后端为只读：{runtime.Options.DisplayName}");
            if (!runtime.Online)
                throw new PoolException(PoolError.BackendOffline,
                    $"文件所在后端离线：{runtime.Options.DisplayName}。为避免产生两份副本，本次写入已拒绝。");

            var physical = Combine(runtime.Root, rel);
            var stream = OpenStream(physical, mode, access, share, options, rel);
            runtime.Engine.Invalidate(rel);
            return stream;
        }

        if (mode == FileMode.Open || mode == FileMode.Truncate)
            throw new PoolException(PoolError.NotFound, $"文件不存在：{dokanPath}");

        var chosen = Placement.Choose(_options, SnapshotCandidates());
        if (!chosen.Ok)
        {
            throw chosen.Failure switch
            {
                PlacementFailure.NoWritableBackend => new PoolException(PoolError.AccessDenied, "没有可写的后端（全部为只读）。"),
                PlacementFailure.AllOffline => new PoolException(PoolError.BackendOffline, "所有可写后端都不可达，请检查存储设备状态。"),
                _ => new PoolException(PoolError.DiskFull, "所有可写后端都已低于预留空间。"),
            };
        }

        var target = _backends[_order[chosen.Index]];
        var targetPath = Combine(target.Root, rel);
        EnsurePhysicalDirectory(target, rel);

        var created = OpenStream(targetPath, mode, access, share, options, rel);
        _index.Put(new FileRecord(rel, target.Id, 0, DateTime.UtcNow.Ticks));
        target.Engine.Invalidate(rel);
        return created;
    }

    private static FileStream OpenStream(string physicalPath, FileMode mode, FileAccess access, FileShare share,
        FileOptions options, string rel)
    {
        var modeToUse = mode switch
        {
            FileMode.Create => FileMode.Create,
            FileMode.CreateNew => FileMode.CreateNew,
            FileMode.Append => FileMode.Append,
            FileMode.OpenOrCreate => FileMode.OpenOrCreate,
            _ => mode,
        };

        try
        {
            return new FileStream(physicalPath, modeToUse, access, share, 64 * 1024,
                options & (FileOptions.SequentialScan | FileOptions.RandomAccess | FileOptions.WriteThrough));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PoolException(PoolError.AccessDenied, $"无法写入：{physicalPath}", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new PoolException(PoolError.PathNotFound, $"后端目录不存在：{physicalPath}", ex);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 183 or 80)
        {
            // ERROR_ALREADY_EXISTS(183) / ERROR_FILE_EXISTS(80)：CreateNew 撞到已有文件
            throw new PoolException(PoolError.AlreadyExists, $"同名文件已存在：{rel}", ex);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            throw new PoolException(PoolError.Sharing, $"文件被占用：{rel}", ex);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 39 or 112)
        {
            throw new PoolException(PoolError.DiskFull, "磁盘空间不足。", ex);
        }
        catch (IOException ex)
        {
            throw new PoolException(PoolError.Io, ex.Message, ex);
        }
    }

    private static void EnsurePhysicalDirectory(BackendRuntime runtime, string relativePath)
    {
        var parent = PoolIndex.ParentOf(relativePath);
        if (parent.Length == 0) return;
        var physical = Path.Combine(runtime.Root, parent);
        if (!Directory.Exists(physical)) Directory.CreateDirectory(physical);
    }

    /// <summary>写入结束（或刷盘）后把长度与时间写回索引。</summary>
    public void CommitWrite(string? dokanPath, long length, DateTime? lastWriteUtc = null)
    {
        var rel = ToRelative(dokanPath);
        var record = _index.TryGet(rel);
        if (record == null) return;
        _index.UpdateMetadata(rel, length, (lastWriteUtc ?? DateTime.UtcNow).Ticks);
        if (_backends.TryGetValue(record.BackendId, out var runtime)) runtime.Engine.Invalidate(rel);
    }

    /// <summary>写入中途失败：登记残片，等后端恢复后清理。</summary>
    public void NotifyPartialWrite(string? dokanPath)
    {
        var rel = ToRelative(dokanPath);
        var record = _index.TryGet(rel);
        if (record == null) return;

        lock (_sync)
        {
            if (!_pendingCleanup.TryGetValue(record.BackendId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _pendingCleanup[record.BackendId] = set;
            }
            set.Add(rel);
        }
        _log.Warn($"写入中断，已登记待清理残片：{rel}");
    }

    private void FlushPendingCleanup(BackendRuntime runtime)
    {
        HashSet<string>? pending;
        lock (_sync)
        {
            if (!_pendingCleanup.TryGetValue(runtime.Id, out pending) || pending.Count == 0) return;
            _pendingCleanup.Remove(runtime.Id);
        }

        foreach (var rel in pending)
        {
            var record = _index.TryGet(rel);
            if (record != null && string.Equals(record.BackendId, runtime.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var physical = Combine(runtime.Root, rel);
                if (File.Exists(physical)) File.Delete(physical);
                _log.Info($"已清理残片：{physical}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"残片清理失败 {rel}：{ex.Message}");
            }
        }
    }

    // ---------- 删除与移动 ----------

    public void Delete(string? dokanPath)
    {
        var resolved = Locate(dokanPath)
                       ?? throw new PoolException(PoolError.NotFound, $"文件不存在：{dokanPath}");
        var runtime = resolved.Backend;

        if (runtime.Options.ReadOnly)
            throw new PoolException(PoolError.AccessDenied, $"后端为只读：{runtime.Options.DisplayName}");
        if (!runtime.Online)
            throw new PoolException(PoolError.BackendOffline, $"文件所在后端离线：{runtime.Options.DisplayName}");

        try
        {
            runtime.Engine.Invalidate(resolved.RelativePath);
            if (File.Exists(resolved.PhysicalPath)) File.Delete(resolved.PhysicalPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PoolException(PoolError.AccessDenied, ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new PoolException(PoolError.Io, ex.Message, ex);
        }

        _index.Remove(resolved.RelativePath);
    }

    public void Move(string? oldPath, string? newPath, bool replace)
    {
        var id = ToRelative(oldPath);
        var target = ToRelative(newPath);
        if (id.Length == 0 || target.Length == 0)
            throw new PoolException(PoolError.InvalidPath, "路径为空。");

        var resolved = Locate(oldPath)
                       ?? throw new PoolException(PoolError.NotFound, $"文件不存在：{oldPath}");
        var source = resolved.Backend;

        if (source.Options.ReadOnly)
            throw new PoolException(PoolError.AccessDenied, $"后端为只读：{source.Options.DisplayName}");
        if (!source.Online)
            throw new PoolException(PoolError.BackendOffline, $"文件所在后端离线：{source.Options.DisplayName}");

        var existingTarget = _index.TryGet(target);
        if (existingTarget != null)
        {
            if (!replace)
                throw new PoolException(PoolError.AlreadyExists, $"目标已存在：{newPath}");

            var occupied = RequireBackend(existingTarget.BackendId);
            if (occupied.Options.ReadOnly)
                throw new PoolException(PoolError.AccessDenied, $"目标后端为只读：{occupied.Options.DisplayName}");
            if (!occupied.Online)
                throw new PoolException(PoolError.BackendOffline, $"目标后端离线：{occupied.Options.DisplayName}");

            try
            {
                occupied.Engine.Invalidate(target);
                var occupiedPath = Combine(occupied.Root, target);
                if (File.Exists(occupiedPath)) File.Delete(occupiedPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new PoolException(PoolError.Io, ex.Message, ex);
            }
            _index.Remove(target);
        }

        try
        {
            if (source.Options.ReadOnly)
                throw new PoolException(PoolError.AccessDenied, $"后端为只读：{source.Options.DisplayName}");

            EnsurePhysicalDirectory(source, target);
            source.Engine.Invalidate(id);
            source.Engine.Invalidate(target);
            File.Move(resolved.PhysicalPath, Combine(source.Root, target));
            _index.Rename(id, target);
        }
        catch (PoolException)
        {
            throw;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 183)
        {
            throw new PoolException(PoolError.AlreadyExists, $"目标已存在：{newPath}", ex);
        }
        catch (IOException ex)
        {
            throw new PoolException(PoolError.Io, ex.Message, ex);
        }
    }

    /// <summary>
    /// 目录改名。索引里的整棵子树一次性平移；物理文件在各自后端内移动。
    /// 任一涉及后端只读或离线时整体拒绝，避免只搬了一半。
    /// </summary>
    public void MoveDirectory(string? oldPath, string? newPath, bool replace)
    {
        var id = ToRelative(oldPath);
        var target = ToRelative(newPath);
        if (id.Length == 0 || target.Length == 0)
            throw new PoolException(PoolError.InvalidPath, "路径为空。");

        if (!_index.ContainsDirectory(id))
            throw new PoolException(PoolError.PathNotFound, $"目录不存在：{oldPath}");
        if (string.Equals(id, target, StringComparison.OrdinalIgnoreCase) || PathValidator.IsUnder(target, id))
            throw new PoolException(PoolError.InvalidPath, "不能把目录移动到自身内部。");

        if (_index.ContainsDirectory(target) || _index.TryGet(target) != null)
        {
            if (!replace)
                throw new PoolException(PoolError.AlreadyExists, $"目标已存在：{newPath}");
            throw new PoolException(PoolError.AccessDenied, "不能覆盖已存在的目录。");
        }

        var groups = _index.FilesUnder(id)
            .GroupBy(f => f.BackendId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            var runtime = RequireBackend(group.Key);
            if (runtime.Options.ReadOnly)
                throw new PoolException(PoolError.AccessDenied, $"后端为只读：{runtime.Options.DisplayName}");
            if (!runtime.Online)
                throw new PoolException(PoolError.BackendOffline, $"后端离线：{runtime.Options.DisplayName}");
        }

        foreach (var group in groups)
        {
            var runtime = _backends[group.Key];
            foreach (var file in group)
            {
                var newRel = target + file.RelativePath[id.Length..];
                var from = Combine(runtime.Root, file.RelativePath);
                var to = Combine(runtime.Root, newRel);
                try
                {
                    var parent = Path.GetDirectoryName(to);
                    if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                    runtime.Engine.Invalidate(file.RelativePath);
                    runtime.Engine.Invalidate(newRel);
                    if (File.Exists(from)) File.Move(from, to);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new PoolException(PoolError.Io, $"目录移动失败（{file.RelativePath}）：{ex.Message}", ex);
                }
            }
        }

        // 旧目录可能变成多层空壳，从最深处往上清，失败不影响语义。
        foreach (var runtime in _backends.Values)
        {
            try
            {
                var physical = Combine(runtime.Root, id);
                if (!Directory.Exists(physical)) continue;

                var shells = Directory.EnumerateDirectories(physical, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length)
                    .ToList();

                foreach (var shell in shells)
                {
                    if (!Directory.EnumerateFileSystemEntries(shell).Any()) Directory.Delete(shell);
                }

                if (!Directory.EnumerateFileSystemEntries(physical).Any()) Directory.Delete(physical);
            }
            catch
            {
                // 忽略
            }
        }

        _index.RenameDirectory(id, target);
    }

    // ---------- 属性与空间 ----------

    public (long Free, long Total) GetFreeSpace()
    {
        long free = 0, total = 0;
        foreach (var id in _order)
        {
            var runtime = _backends[id];
            if (runtime.TotalBytes <= 0) continue;
            free += Math.Max(0, runtime.FreeBytes);
            total += runtime.TotalBytes;
        }
        return (free, total);
    }

    public IReadOnlyList<BackendCandidate> SnapshotCandidates() =>
        _order.Select(id =>
        {
            var runtime = _backends[id];
            return new BackendCandidate(runtime.Id, runtime.Options.ReadOnly, runtime.Online,
                runtime.FreeBytes, runtime.TotalBytes);
        }).ToList();

    public bool TryGetRecord(string? dokanPath, out FileRecord? record)
    {
        var rel = ToRelative(dokanPath);
        record = _index.TryGet(rel);
        if (record == null)
        {
            EnsurePathEnumerated(PoolIndex.ParentOf(rel));
            record = _index.TryGet(rel);
        }
        return record != null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 探测线程可能正卡在一个无法取消的 Directory.Exists 上（SMB 不可达时要几分钟）。
        // 它是后台线程，不阻止进程退出；Join 只等一小会儿，等不到就不等了，
        // 也不释放 _probeStop，避免线程还在 Wait 时抛 ObjectDisposedException。
        _probeStop.Set();
        var joined = true;
        try
        {
            joined = _probeThread?.Join(TimeSpan.FromMilliseconds(1500)) ?? true;
        }
        catch
        {
            joined = false;
        }

        if (joined) _probeStop.Dispose();

        foreach (var runtime in _backends.Values) runtime.Engine.Dispose();
        try { _profile?.Dispose(); } catch { /* ignore */ }
        _index.Dispose();
    }

    /// <summary>查询卷剩余空间，支持 UNC 路径。</summary>
    public static class VolumeInfo
    {
        public static (long Free, long Total) Query(string path)
        {
            if (!GetDiskFreeSpaceExW(path, out var available, out var total, out _))
                return (0, 0);
            return ((long)Math.Min(available, long.MaxValue), (long)Math.Min(total, long.MaxValue));
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetDiskFreeSpaceExW(string directoryName,
            out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
    }
}
