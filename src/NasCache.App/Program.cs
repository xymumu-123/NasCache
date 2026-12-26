using System.Globalization;
using System.Text;
using DokanNet;
using NasCache.Core;

namespace NasCache.App;

internal static class Program
{
    private const string ProductName = "NasCache";
    private const string ProductVersion = "v0.5.1";
    private const string DefaultConfigName = "nascache.json";

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "mount", "status", "warm", "purge", "bench", "init", "rebuild", "prune", "profile", "help", "version",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "readonly", "no-ram", "no-prefetch", "no-validate", "quiet", "help", "apply", "dry-run",
        "all", "advise", "yes", "overall", "targets",
    };

    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // 某些终端不支持修改编码，忽略
        }

        try
        {
            var cli = ParseArgs(args);
            return cli.Command switch
            {
                "help" => PrintHelp(),
                "version" => PrintVersion(),
                "init" => Init(cli),
                "status" => Status(cli),
                "purge" => Purge(cli),
                "warm" => Warm(cli),
                "bench" => Bench(cli),
                "rebuild" => Rebuild(cli),
                "prune" => Prune(cli),
                "profile" => Profile(cli),
                _ => Mount(cli),
            };
        }
        catch (DllNotFoundException ex)
        {
            Console.Error.WriteLine($"未找到 Dokan 驱动（{ex.Message}）");
            Console.Error.WriteLine("请以管理员身份安装 Dokan 2.3.1 驱动，然后重新运行。");
            return 3;
        }
        catch (DokanException ex)
        {
            Console.Error.WriteLine($"Dokan 驱动错误：{ex.Message}");
            Console.Error.WriteLine("请先安装 Dokan 驱动（需要管理员权限）。");
            return 3;
        }
        catch (PoolException ex)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
    }

    // ---------- 命令 ----------

    private static int Mount(CliArgs cli)
    {
        var pool = ResolvePool(cli, out var configPath);
        using var log = CreateLog(pool.Cache, echoToConsole: false);

        if (!IsAdministrator())
        {
            if (TryRelaunchElevated(cli.Raw)) return 0;

            Console.Error.WriteLine("挂载虚拟盘需要管理员权限（Dokan 驱动要求），请以管理员身份运行。");
            return 2;
        }

        PrintBanner(pool, configPath);

        if (pool.Backends.Count == 0)
        {
            log.Error("没有配置任何后端目录");
            Console.Error.WriteLine("没有配置任何后端目录。");
            Console.Error.WriteLine("用 --backend=<路径> 指定至少一个后端，或先在 GUI 里添加后端再挂载。");
            return 2;
        }

        var unreachable = pool.Backends.Where(b => !Directory.Exists(b.Path)).ToList();
        if (unreachable.Count > 0)
        {
            foreach (var backend in unreachable)
            {
                log.Error($"后端路径不可访问：{backend.Path}");
                Console.Error.WriteLine($"无法访问后端：{backend.Path}");
            }
            Console.Error.WriteLine("请确认目录存在；UNC 路径还需确认网络共享已建立会话。");
            return 2;
        }

        var mountPoint = pool.MountPoint;
        if (Directory.Exists(mountPoint + "\\"))
        {
            log.Error($"盘符已被占用：{mountPoint}");
            Console.Error.WriteLine($"盘符已被占用：{mountPoint}，可用 --mount=Y: 指定其他盘符。");
            return 2;
        }

        EnsureLocalCacheDirectory(pool.Cache, log);

        using var router = new PoolRouter(pool, log);
        router.Initialize();

        var first = router.Backends.FirstOrDefault();
        if (first != null && !cli.Has("quiet"))
        {
            first.Engine.OnStats = _ => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {DescribePool(router)}");
        }

        var fileSystem = new AggregateFileSystem(router, log);
        var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };

        DokanInstance instance;
        using var dokan = new Dokan(new DokanLoggerAdapter(log));
        instance = new DokanInstanceBuilder(dokan)
            .ConfigureOptions(o =>
            {
                o.Options = DokanOptions.FixedDrive;
                o.MountPoint = mountPoint + "\\";
                o.TimeOut = TimeSpan.FromSeconds(30);
                o.SingleThread = false;
            })
            .Build(fileSystem);

        using (instance)
        {
            Console.WriteLine($"已挂载 {mountPoint}\\ → {DescribeBackends(router)}");
            Console.WriteLine($"策略 {pool.Placement}，缓存目录 {pool.CacheRoot}，" +
                              $"SSD 上限 {pool.Cache.SsdCacheSizeGb:0.#} GB，RAM 缓存 " +
                              $"{(pool.Cache.RamCacheEnabled ? pool.Cache.RamCacheSizeMb + " MB" : "关闭")}");

            // 索引在后台补齐，挂载本身不等扫描；浏览未扫到的目录时会现场枚举。
            using var fillCts = new CancellationTokenSource();
            if (!cli.Has("no-fill"))
            {
                var verbose = !cli.Has("quiet");
                _ = Task.Run(() =>
                {
                    try
                    {
                        router.FillMissing(fillCts.Token, new Progress<FillProgress>(p =>
                        {
                            if (!verbose) return;
                            if (p.Completed)
                                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 索引补齐完成：{p.DirectoriesDone} 个目录，{p.FilesKnown} 个文件");
                            else if (p.DirectoriesDone % 200 == 0)
                                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] 索引补齐中：{p.DirectoriesDone} 个目录，{p.FilesKnown} 个文件（{p.CurrentDirectory}）");
                        }));
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { log.Warn($"索引补齐中断：{ex.Message}"); }
                });
            }

            Console.WriteLine("按 Ctrl+C 卸载并退出。");

            var exitAfterSeconds = ParseInt(cli.Get("exit-after"), 0);
            var deadline = exitAfterSeconds > 0 ? DateTime.UtcNow.AddSeconds(exitAfterSeconds) : DateTime.MaxValue;
            if (exitAfterSeconds > 0) Console.WriteLine($"{exitAfterSeconds} 秒后自动卸载（--exit-after）。");

            while (!stop.IsSet && instance.IsFileSystemRunning() && DateTime.UtcNow < deadline)
            {
                stop.Wait(500);
            }

            try { fillCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        SavePoolStats(router, pool.CacheRoot);
        var final = DescribePool(router);
        Console.WriteLine($"已卸载。{final}");
        log.Info($"运行结束。{final}");
        return 0;
    }

    private static int Status(CliArgs cli)
    {
        var pool = ResolvePool(cli, out var configPath);

        Console.WriteLine($"{ProductName} {ProductVersion}");
        Console.WriteLine($"配置文件：{configPath}");
        Console.WriteLine($"挂载点：{pool.MountPoint} | 策略：{pool.Placement} | 缓存目录：{pool.CacheRoot}");
        Console.WriteLine($"预留空间/后端：{CacheStatsSnapshot.FormatSize(pool.ReserveBytes ?? Placement.MinimumReserveBytes)}");

        foreach (var backend in pool.Backends)
        {
            var snapshot = CacheStatsSnapshot.TryLoad(Path.Combine(pool.CacheRoot, backend.Id, "stats.json"));
            var kind = backend.ReadOnly ? "只读" : "读写";
            Console.WriteLine();
            Console.WriteLine($"[{backend.Id}] {backend.Path}（{backend.Kind}，{kind}）");
            if (snapshot == null)
            {
                Console.WriteLine("  暂无运行统计。");
                continue;
            }
            Console.WriteLine($"  {snapshot.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} {snapshot.ToConsoleLine()}");
        }

        return 0;
    }

    private static int Warm(CliArgs cli)
    {
        var pool = ResolvePool(cli, out _);
        var target = cli.Positional.FirstOrDefault() ?? "\\";
        using var log = CreateLog(pool.Cache, echoToConsole: true);

        using var router = new PoolRouter(pool, log);
        router.Initialize();

        var rel = PoolRouter.ToRelative(target);
        var records = router.Index.FilesUnder(rel);
        if (records.Count == 0)
        {
            Console.Error.WriteLine($"虚拟盘 {(rel.Length == 0 ? "\\" : rel)} 下没有可预热的文件（后端需先建立索引）。");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.WriteLine("正在停止预热...");
        };

        Console.WriteLine($"开始预热 {(rel.Length == 0 ? "\\" : rel)} → 共 {records.Count} 个文件");
        long bytes = 0, files = 0, skipped = 0;
        var buffer = new byte[256 * 1024];
        var started = DateTime.UtcNow;
        var last = started;

        foreach (var record in records)
        {
            if (cts.IsCancellationRequested) break;
            try
            {
                using var handle = router.OpenRead(record.RelativePath);
                long offset = 0;
                while (true)
                {
                    var read = handle.Read(offset, buffer, buffer.Length);
                    if (read <= 0) break;
                    offset += read;
                }
                bytes += handle.Length;
                files++;
            }
            catch (PoolException)
            {
                skipped++;
            }
            catch (IOException)
            {
                skipped++;
            }

            if ((DateTime.UtcNow - last).TotalSeconds < 1) continue;
            last = DateTime.UtcNow;
            Console.WriteLine($"已预热 {files}/{records.Count}，{CacheStatsSnapshot.FormatSize(bytes)}");
        }

        var elapsed = DateTime.UtcNow - started;
        Console.WriteLine($"预热完成：{files} 个文件，{CacheStatsSnapshot.FormatSize(bytes)}" +
                          (skipped > 0 ? $"，跳过 {skipped} 个" : string.Empty) +
                          $"，耗时 {elapsed:mm\\:ss}");
        return 0;
    }

    private static int Purge(CliArgs cli)
    {
        var pool = ResolvePool(cli, out _);
        using var log = CreateLog(pool.Cache, echoToConsole: false);
        using var router = new PoolRouter(pool, log);
        router.Initialize();

        foreach (var backend in router.Backends)
        {
            backend.Engine.Purge();
            Console.WriteLine($"已清空 [{backend.Id}] {backend.CacheOptions.CacheDirectory}");
        }
        return 0;
    }

    /// <summary>
    /// 清理缓存根下已不属于当前后端的子目录。
    /// 后端 Id 由路径派生，改过路径或删过后端后旧目录就永远无主，占着 SSD 不会再被读写。
    /// 默认只列出，加 --apply 才删。
    /// </summary>
    private static int Prune(CliArgs cli)
    {
        var pool = ResolvePool(cli, out _);
        using var log = CreateLog(pool.Cache, echoToConsole: true);
        using var router = new PoolRouter(pool, log);
        router.Initialize();

        var dryRun = !cli.Has("apply");
        Console.WriteLine($"缓存根目录：{pool.CacheRoot}");
        Console.WriteLine($"当前后端：{string.Join("、", router.Backends.Select(b => b.Id))}");

        var result = router.PruneOrphanCacheDirectories(dryRun);
        if (result.AbortReason != null)
        {
            Console.Error.WriteLine(result.AbortReason);
            return 2;
        }

        if (result.Targets.Count == 0)
        {
            Console.WriteLine("没有无主缓存目录。");
            return 0;
        }

        if (result.DryRun)
        {
            Console.WriteLine($"可清理 {result.Targets.Count} 个目录，共 {CacheStatsSnapshot.FormatSize(result.TargetBytes)}；" +
                              "确认无误后加 --apply 执行删除。");
            return 0;
        }

        Console.WriteLine($"已删除 {result.RemovedCount} 个目录，释放 {CacheStatsSnapshot.FormatSize(result.FreedBytes)}" +
                          (result.SkippedCount > 0 ? $"，跳过 {result.SkippedCount} 个" : string.Empty) +
                          (result.FailedCount > 0 ? $"，失败 {result.FailedCount} 个（可能正被占用）" : string.Empty));
        return result.FailedCount > 0 ? 1 : 0;
    }

    /// <summary>对单个文件做顺序与随机读基准，用于验收「首次读后端 / 再次读本地缓存」的效果。</summary>
    private static int Bench(CliArgs cli)
    {
        var pool = ResolvePool(cli, out _);
        var target = cli.Positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(target))
        {
            Console.Error.WriteLine("用法：nascache bench <虚拟文件路径> [--iterations=3] [--random-ops=2000]");
            return 2;
        }

        using var log = CreateLog(pool.Cache, echoToConsole: false);
        using var router = new PoolRouter(pool, log);
        router.Initialize();

        var rel = PoolRouter.ToRelative(target);
        var resolved = router.Locate(rel);
        if (resolved == null)
        {
            Console.Error.WriteLine($"虚拟盘里没有该文件：{rel}（可用 rebuild 重建索引）");
            return 2;
        }

        var iterations = Math.Max(1, ParseInt(cli.Get("iterations"), 3));
        var randomOps = Math.Max(0, ParseInt(cli.Get("random-ops"), 2000));

        var fileLength = resolved.Record.Length;
        Console.WriteLine($"基准文件：{rel}（{CacheStatsSnapshot.FormatSize(fileLength)}，位于 {resolved.Backend.Options.DisplayName}）");

        var buffer = new byte[64 * 1024];
        for (var pass = 1; pass <= iterations; pass++)
        {
            var stats = resolved.Backend.Engine.Stats;
            var ramBefore = stats.RamOps;
            var ssdBefore = stats.SsdOps;
            var backendBefore = stats.SmbOps;

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            long bytes = 0;
            using (var handle = router.OpenRead(rel))
            {
                long offset = 0;
                while (true)
                {
                    var read = handle.Read(offset, buffer, buffer.Length);
                    if (read <= 0) break;
                    offset += read;
                    bytes += read;
                }
            }
            stopwatch.Stop();

            var tier = stats.RamOps > ramBefore ? "RAM"
                : stats.SsdOps > ssdBefore ? "SSD"
                : stats.SmbOps > backendBefore ? "后端"
                : "?";
            var seconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 1e-6);
            Console.WriteLine($"顺序读取 第 {pass} 轮：{CacheStatsSnapshot.FormatSize(bytes)} / {stopwatch.ElapsedMilliseconds} ms = " +
                              $"{bytes / 1024d / 1024d / seconds:0.0} MB/s（来源 {tier}）");
        }

        if (randomOps > 0 && fileLength > 8192)
        {
            using var handle = router.OpenRead(rel);
            var random = new Random(42);
            var small = new byte[4096];
            for (var i = 0; i < 50; i++) handle.Read((long)(random.NextDouble() * (fileLength - 4096)), small, small.Length);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < randomOps; i++)
            {
                var offset = (long)(random.NextDouble() * (fileLength - 4096));
                handle.Read(offset, small, small.Length);
            }
            stopwatch.Stop();
            Console.WriteLine($"随机 4KB 读取 {randomOps} 次：平均 {stopwatch.Elapsed.TotalMilliseconds * 1000 / randomOps:0} µs/次");
        }

        Console.WriteLine(DescribePool(router));
        return 0;
    }

    private static int Rebuild(CliArgs cli)
    {
        var pool = ResolvePool(cli, out _);
        using var log = CreateLog(pool.Cache, echoToConsole: true);
        using var router = new PoolRouter(pool, log);
        router.Initialize();

        var backends = router.Backends.Select(b => (b.Id, b.Root)).ToList();
        router.Index.FillFromDisk(backends, pool.Exclusions.ToList(),
            CancellationToken.None, null, reset: true);
        router.Index.Compact();

        Console.WriteLine($"索引已重建：{router.Index.DirectoryCount} 个目录，{router.Index.FileCount} 个文件。");
        return 0;
    }

    /// <summary>访问画像：查看整体/文件夹/进程、块大小建议、清空（不含导出导入，导出导入属于 0.4.1+）。</summary>
    private static int Profile(CliArgs cli)
    {
        var action = (cli.Positional.FirstOrDefault() ?? "list").ToLowerInvariant();
        var pool = ResolvePool(cli, out _, createIfMissing: false);
        using var log = CreateLog(pool.Cache, echoToConsole: false);
        var directory = Path.Combine(pool.CacheRoot, "profiles", "v1");
        var options = pool.Cache.Profile;

        if (action is "help" or "-h" or "/?")
        {
            PrintProfileHelp();
            return 0;
        }

        if (action == "warm")
            return ProfileWarm(cli, pool, log);

        using var recorder = new ProfileRecorder(options, directory, log, pool.Cache.BlockSizeKb);
        recorder.Initialize();

        switch (action)
        {
            case "list":
                return ProfileList(recorder);

            case "folder":
            {
                var target = cli.Positional.Skip(1).FirstOrDefault() ?? "\\";
                var top = Math.Max(1, ParseInt(cli.Get("top"), 20));
                var view = recorder.Query(ProfileDimension.Folder, target, top);
                PrintProfileView(view, top);
                return 0;
            }

            case "process":
            {
                if (cli.Positional.Count < 2)
                {
                    Console.Error.WriteLine("用法：nascache profile process <exe名> [--top N]");
                    return 2;
                }
                var target = cli.Positional[1];
                var top = Math.Max(1, ParseInt(cli.Get("top"), 20));
                var view = recorder.Query(ProfileDimension.Process, target, top);
                if (view.MatchingFiles == 0 && view.ReadOps == 0)
                {
                    Console.Error.WriteLine($"画像中没有进程 {target} 的读取记录。");
                    return 2;
                }
                PrintProfileView(view, top);
                return 0;
            }

            case "advise":
            {
                ProfileDimensionView view;
                if (cli.Get("process") is { Length: > 0 } proc)
                    view = recorder.Query(ProfileDimension.Process, proc, 1);
                else if (cli.Get("folder") is { Length: > 0 } folder)
                    view = recorder.Query(ProfileDimension.Folder, folder, 1);
                else
                    view = recorder.Query(ProfileDimension.Overall, null, 1);
                PrintProfileAdvice(view);
                return 0;
            }

            case "export":
                return ProfileExport(cli, recorder);

            case "import":
                return ProfileImport(cli, recorder);

            case "clear":
            {
                if (!cli.Has("yes"))
                {
                    Console.Error.WriteLine("清空画像需要加 --yes 确认。");
                    return 2;
                }

                if (cli.Has("all"))
                {
                    recorder.ClearAll();
                    Console.WriteLine("已清空全部访问画像。");
                    return 0;
                }

                if (cli.Get("folder") is { Length: > 0 } folder)
                {
                    var removed = recorder.ClearFolder(folder);
                    Console.WriteLine($"已清理文件夹 {folder} 下的画像：{removed} 个文件记录。");
                    return 0;
                }

                if (cli.Get("process") is { Length: > 0 } proc)
                {
                    var affected = recorder.ClearProcess(proc);
                    Console.WriteLine($"已清理进程 {proc} 的画像归属：涉及 {affected} 个文件记录。");
                    return 0;
                }

                Console.Error.WriteLine("请指定 --all、--folder=<路径> 或 --process=<exe名>。");
                return 2;
            }

            default:
                Console.Error.WriteLine($"未知的 profile 子命令：{action}");
                PrintProfileHelp();
                return 2;
        }
    }


    private static int ProfileExport(CliArgs cli, ProfileRecorder recorder)
    {
        var hasOverall = cli.Has("overall");
        var folder = cli.Get("folder");
        var process = cli.Get("process");
        var count = (hasOverall ? 1 : 0) + (string.IsNullOrWhiteSpace(folder) ? 0 : 1) + (string.IsNullOrWhiteSpace(process) ? 0 : 1);
        if (count != 1)
        {
            Console.Error.WriteLine("请指定且仅指定一个维度：--overall、--folder=<虚拟路径> 或 --process=<exe名>。");
            return 2;
        }

        ProfileDimension dimension;
        string? target;
        if (hasOverall)
        {
            dimension = ProfileDimension.Overall;
            target = null;
        }
        else if (!string.IsNullOrWhiteSpace(folder))
        {
            dimension = ProfileDimension.Folder;
            target = folder;
        }
        else
        {
            dimension = ProfileDimension.Process;
            target = process;
        }

        var outPath = cli.Get("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            var token = dimension == ProfileDimension.Overall ? "all" : SafeFileToken(target ?? "", 40);
            var name = $"nascache-profile-{ProfileExchangeFormat.ToDimString(dimension)}-{token}-{DateTime.Now:yyyyMMdd-HHmmss}.ncp.jsonl";
            outPath = Path.Combine(Environment.CurrentDirectory, name);
        }

        var result = recorder.Export(dimension, target, outPath);
        if (!result.Ok)
        {
            Console.Error.WriteLine("导出失败：" + result.Error);
            return 1;
        }

        var label = result.Dimension switch
        {
            ProfileDimension.Folder => $"文件夹 {result.Target}",
            ProfileDimension.Process => $"进程 {result.Target}",
            _ => "整体",
        };
        Console.WriteLine($"已导出访问画像（{label}）：{result.Path}");
        Console.WriteLine($"文件 {result.Files} | 块 {result.Blocks} | 进程 {result.Processes} | 大小 {CacheStatsSnapshot.FormatSize(result.Bytes)} | 用时 {result.ElapsedMs} ms");
        Console.WriteLine(result.Dimension == ProfileDimension.Process
            ? "此文件可分享给其他用户导入，并按该进程预热（导入时按文件内进程名原样归属）。"
            : "此文件仅限本机使用（含 machineId 绑定），请勿分享给他人。");
        return 0;
    }

    private static int ProfileImport(CliArgs cli, ProfileRecorder recorder)
    {
        var file = cli.Positional.Skip(1).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(file))
        {
            Console.Error.WriteLine("用法：nascache profile import <文件.ncp.jsonl> [--dry-run]");
            return 2;
        }

        var dryRun = cli.Has("dry-run");
        var preview = recorder.Import(file, dryRun: true);
        if (!preview.Ok)
        {
            Console.Error.WriteLine("导入失败：" + preview.Error);
            return 1;
        }

        PrintImportPreview(file, preview);
        if (dryRun)
        {
            Console.WriteLine("（预览模式：未写入画像）");
            return 0;
        }

        var result = recorder.Import(file, dryRun: false);
        if (!result.Ok)
        {
            Console.Error.WriteLine("导入失败：" + result.Error);
            return 1;
        }

        Console.WriteLine($"导入完成：新增文件 {result.NewFiles} | 新增块 {result.NewBlocks} | 补入进程归属 {result.MergedAttributions} | 新增进程 {result.NewProcesses}");
        Console.WriteLine($"跳过：坏行 {result.SkippedBadLines} | 旧版本文件的块 {result.SkippedOldVersionBlocks} | 超上限的块 {result.SkippedLimitBlocks}" +
                          $" | 超 90 天清零热度 {result.StaleHeatCleared} | 裁剪 文件 {result.TrimmedFiles} / 块 {result.TrimmedBlocks}");
        Console.WriteLine($"本地画像现有：文件 {result.LocalFilesAfter} | 块 {result.LocalBlocksAfter} | 进程 {result.LocalProcessesAfter}");
        if (result.NewFiles == 0 && result.NewBlocks == 0 && result.MergedAttributions == 0 && result.NewProcesses == 0)
            Console.WriteLine("本地记录已完整，没有需要补充的内容（导入仅补充缺失）。");
        if (result.DiskWriteFailed)
        {
            Console.Error.WriteLine("警告：内存已导入，但落盘失败；请检查缓存盘空间，稍后会由后台重试。");
            return 1;
        }
        return 0;
    }

    private static void PrintImportPreview(string file, ProfileImportResult preview)
    {
        var header = preview.Header;
        if (header == null) return;
        var dim = header.Dimension switch
        {
            ProfileDimension.Folder => $"文件夹 {header.Target}",
            ProfileDimension.Process => $"进程 {header.Target}",
            _ => "整体",
        };
        var machine = header.Dimension == ProfileDimension.Process
            ? "未绑定（可跨机导入）"
            : header.MachineId;
        var created = header.CreatedSec > 0
            ? DateTimeOffset.FromUnixTimeSeconds(header.CreatedSec).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "未知";
        Console.WriteLine($"导入预览：{Path.GetFullPath(file)}");
        Console.WriteLine($"  维度：{dim} | 来源机器：{machine} | 导出时间：{created} | 导出程序：{header.App}");
        Console.WriteLine($"  声明记录：文件 {header.Files} | 块 {header.Blocks} | 进程 {header.Processes} | 跳过坏行 {preview.SkippedBadLines}");
        Console.WriteLine($"  预计补充：新增文件 {preview.NewFiles} | 新增块 {preview.NewBlocks} | 补入归属 {preview.MergedAttributions} | 新增进程 {preview.NewProcesses}" +
                          $" | 旧版本块跳过 {preview.SkippedOldVersionBlocks} | 超上限块 {preview.SkippedLimitBlocks} | 超 90 天热度清零 {preview.StaleHeatCleared}");
        Console.WriteLine("  规则：仅补充缺失（已有统计与进程名不改动）；文件已更新时只补进程归属不补块。");
    }

    private static int ProfileWarm(CliArgs cli, PoolOptions pool, Log log)
    {
        var folder = cli.Get("folder");
        var process = cli.Get("process");
        var targets = cli.Has("targets");
        var count = (string.IsNullOrWhiteSpace(folder) ? 0 : 1) + (string.IsNullOrWhiteSpace(process) ? 0 : 1) + (targets ? 1 : 0);
        if (count != 1)
        {
            Console.Error.WriteLine("请指定且仅指定一个预热对象：--folder=<虚拟路径>、--process=<exe名> 或 --targets。");
            return 2;
        }

        var top = Math.Max(0, ParseInt(cli.Get("top"), 0));
        using var cts = new CancellationTokenSource();
        var lastPrint = DateTime.MinValue;
        var options = new ProfileWarmOptions
        {
            TopFiles = top,
            CancellationToken = cts.Token,
            Progress = p =>
            {
                var now = DateTime.UtcNow;
                if (p.FilesDone < p.FilesTotal && (now - lastPrint).TotalMilliseconds < 1000) return;
                lastPrint = now;
                var label = p.Dimension == ProfileDimension.Process ? $"进程 {p.Target}" : $"文件夹 {p.Target}";
                Console.WriteLine($"预热中 [{label}] {p.FilesDone}/{p.FilesTotal}，热块 {p.BlocksWarmed}，读取 {CacheStatsSnapshot.FormatSize(p.Bytes)}  {p.CurrentPath}");
            },
        };
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.WriteLine("正在停止预热...");
        };

        using var router = new PoolRouter(pool, log);
        router.Initialize();

        if (targets)
        {
            var results = ProfileWarmer.WarmTargets(router, options);
            if (results.Count == 1 && results[0].FilesMatched == 0 && !string.IsNullOrEmpty(results[0].Error))
            {
                Console.Error.WriteLine(results[0].Error);
                return 2;
            }

            var anyCandidates = false;
            var failed = false;
            foreach (var result in results)
            {
                PrintWarmResult(result);
                if (!result.Ok) failed = true;
                if (!result.NoCandidates) anyCandidates = true;
            }
            if (!anyCandidates) return 2;
            return failed ? 1 : 0;
        }

        ProfileWarmResult single;
        if (!string.IsNullOrWhiteSpace(folder))
            single = ProfileWarmer.WarmFolder(router, folder, options);
        else
            single = ProfileWarmer.WarmProcess(router, process ?? "", options);

        PrintWarmResult(single);
        if (!single.Ok) return 1;
        if (single.NoCandidates) return 2;
        return 0;
    }

    private static void PrintWarmResult(ProfileWarmResult result)
    {
        if (!result.Ok)
        {
            Console.Error.WriteLine("预热失败：" + result.Error);
            return;
        }

        var label = result.Dimension switch
        {
            ProfileDimension.Process => $"进程 {result.Target}",
            ProfileDimension.Folder => $"文件夹 {result.Target}",
            _ => "目标",
        };
        Console.WriteLine($"== 按画像预热 {label} ==");
        if (result.NoCandidates)
        {
            Console.WriteLine(result.FilesMatched == 0 ? "画像中没有匹配的记录。" : "没有可预热的文件。");
            return;
        }
        Console.WriteLine($"文件：匹配 {result.FilesMatched}，本次计划 {result.FilesPlanned}，预热 {result.FilesWarmed}（整文件/热块）");
        Console.WriteLine($"跳过文件：已缓存 {result.FilesSkippedCached} | 已更新 {result.FilesSkippedUpdated} | 缺失 {result.FilesSkippedMissing}" +
                          $" | 离线 {result.FilesSkippedOffline} | 空文件 {result.FilesSkippedEmpty} | 无热块 {result.FilesSkippedNoBlocks}");
        Console.WriteLine($"热块：计划 {result.BlocksPlanned} | 本次预热 {result.BlocksWarmed} | 已缓存 {result.BlocksSkippedCached} | 失败 {result.BlocksFailed}");
        Console.WriteLine($"读取 {CacheStatsSnapshot.FormatSize(result.Bytes)} | 用时 {result.ElapsedMs} ms" +
                          (result.Canceled ? " | 已取消（已完成部分有效）" : ""));
    }

    private static string SafeFileToken(string text, int maxLength)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var ch in text.Trim('\\', '/'))
        {
            if (ch is '\\' or '/') builder.Append('_');
            else if (Array.IndexOf(invalid, ch) >= 0) builder.Append('_');
            else builder.Append(ch);
            if (builder.Length >= maxLength) break;
        }
        var token = builder.ToString().Trim('_', '.', ' ');
        return token.Length == 0 ? "target" : token;
    }

    private static int ProfileList(ProfileRecorder recorder)
    {
        var overview = recorder.GetOverview();
        Console.WriteLine($"访问画像（{(overview.Enabled ? "采集开启" : "采集关闭")}）：{recorder.FilePath}");
        Console.WriteLine($"占用 {CacheStatsSnapshot.FormatSize(overview.FileBytes)} | 文件 {overview.Files} | 块 {overview.Blocks} | 进程 {overview.Processes}");
        Console.WriteLine($"累计读取 {CacheStatsSnapshot.FormatSize(overview.ReadBytes)} / {overview.ReadOps} 次");

        var processes = recorder.ListProcesses();
        if (processes.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("进程 Top（按热度）：");
            Console.WriteLine($"  {"进程",-28} {"读取",12} {"读取量",10} {"文件",6} {"块",8} {"最后读取",-19}");
            foreach (var p in processes.Take(15))
            {
                Console.WriteLine($"  {Trim(p.Name, 28),-28} {p.ReadOps,12} {CacheStatsSnapshot.FormatSize(p.ReadBytes),10} {p.Files,6} {p.Blocks,8} {BlockSizeAdvisor.FormatTime(p.LastSec),-19}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"整体：{recorder.Query(ProfileDimension.Overall, null, 1).Advice.Message}");
        return 0;
    }

    private static void PrintProfileView(ProfileDimensionView view, int top)
    {
        var label = view.Dimension switch
        {
            ProfileDimension.Folder => $"文件夹 {view.Target}",
            ProfileDimension.Process => $"进程 {view.Target}",
            _ => "整体",
        };

        Console.WriteLine($"== 访问画像 · {label} ==");
        Console.WriteLine($"匹配文件 {view.MatchingFiles}/{view.TotalFiles} 个，块 {view.MatchingBlocks} 个");
        Console.WriteLine($"打开 {view.OpenCount} 次 | 读取 {view.ReadOps} 次 / {CacheStatsSnapshot.FormatSize(view.ReadBytes)} | 最后读取 {BlockSizeAdvisor.FormatTime(view.LastReadSec)}");
        Console.WriteLine($"顺序读 {view.Utilization.SequentialOps} 次 / 随机读 {view.Utilization.RandomOps} 次 | 平均请求 {CacheStatsSnapshot.FormatSize(view.Utilization.AverageRequestBytes)}");
        PrintProfileAdvice(view);

        if (view.TopFiles.Count == 0) return;
        Console.WriteLine();
        Console.WriteLine($"文件 Top {Math.Min(top, view.TopFiles.Count)}（按热度）：");
        Console.WriteLine($"  {"热度",8} {"打开",6} {"读取",8} {"读取量",10} {"平均利用率",8} {"最后读取",-19} 路径");
        foreach (var f in view.TopFiles)
        {
            Console.WriteLine($"  {f.Heat,8:0.##} {f.OpenCount,6} {f.ReadOps,8} {CacheStatsSnapshot.FormatSize(f.ReadBytes),10} {f.AvgUtilization,8:P0} {BlockSizeAdvisor.FormatTime(f.LastReadSec),-19} {f.Path}");
        }
    }

    private static void PrintProfileAdvice(ProfileDimensionView view)
    {
        var util = view.Utilization;
        var advice = view.Advice;
        var dist = util.UtilizationDistribution;
        Console.WriteLine($"块缓存利用率：加权 {util.WeightedUtilization:P1}（样本 {util.SampleBlocks} 块 / {CacheStatsSnapshot.FormatSize(util.SampleBytes)}，有效覆盖 {CacheStatsSnapshot.FormatSize(util.UsefulBytes)}）" +
                          $" | 分布 <25%:{dist[0]} 25~50%:{dist[1]} 50~80%:{dist[2]} ≥80%:{dist[3]}");
        Console.WriteLine($"当前全局块大小 {advice.CurrentBlockSizeKb} KB | 建议：{advice.Message}");
        if (advice.SuggestedBlockSizeKb is { } suggested)
            Console.WriteLine($"-> 推荐块大小：{suggested} KB（只建议，不自动修改；可在界面或配置中手动调整）");
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static void PrintProfileHelp()
    {
        Console.WriteLine("""
用法：
  nascache profile list [选项]
  nascache profile folder <虚拟路径> [--top N]
  nascache profile process <exe名> [--top N]
  nascache profile advise [--folder=<路径> | --process=<exe名>]
  nascache profile export --overall|--folder=<路径>|--process=<exe名> [--out=<文件>]
  nascache profile import <文件.ncp.jsonl> [--dry-run]
  nascache profile warm --folder=<路径>|--process=<exe名>|--targets [--top N]
  nascache profile clear --all|--folder=<路径>|--process=<exe名> --yes
""");
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static int Init(CliArgs cli)
    {
        var pool = ResolvePool(cli, out var configPath, createIfMissing: false);
        pool.Save(PoolConfigPath(configPath));
        Console.WriteLine($"已写入配置：{PoolConfigPath(configPath)}");
        return 0;
    }

    private static int PrintHelp()
    {
        Console.WriteLine($"""
{ProductName} {ProductVersion} - 多路径聚合缓存加速虚拟盘

用法:
  nascache mount   [选项]           挂载虚拟盘（默认命令，常驻运行）
  nascache status  [选项]           查看各后端最近一次的运行统计
  nascache warm <虚拟路径> [选项]   预热：把指定目录整树读入缓存
  nascache bench <虚拟文件> [选项]  对单个文件测试顺序/随机读取性能
  nascache purge   [选项]           清空所有后端的 SSD 缓存
  nascache prune   [--apply]        清理缓存根下已不属于当前后端的子目录（默认只列出）
  nascache rebuild [选项]           从后端实际内容重建索引
  nascache profile <子命令> [选项]  访问画像：list / folder / process / advise / export / import / warm / clear
  nascache init    [选项]           生成默认池配置

选项:
  --config=<路径>          缓存参数配置（默认当前目录 nascache.json）
  --pool-config=<路径>     池配置（默认与缓存配置同目录的 nascache.pool.json）
  --mount=<X:>             虚拟盘符
  --backend=<路径>         后端目录，可重复指定多个（顺序即放置顺序）
                           支持 D:\Games、E:\Assets、\\NAS\Share
  --readonly               所有后端只读
  --readonly-backend=<id>  指定后端只读，可重复；id 形如 b1、b2
  --placement=<策略>       sequential（默认，按顺序填）或 mostfree（选剩余最多）
  --reserve-gb=<数字>      每后端预留空间，默认 max(10GB, 1%)
  --metadata=<路径>        索引/元数据目录（默认 %ProgramData%\NasCache\pool）
  --cache=<路径>           SSD 缓存根目录（必须在本地磁盘）
  --ssd-gb=<数字>          SSD 缓存容量上限（每个后端各自的上限，N 个后端合计 N 倍），0 表示不限制
  --ram-mb=<数字>          RAM 缓存容量（同样按后端各自计算），0 表示关闭
  --ram-max-mb=<数字>      允许进入 RAM 的单文件上限
  --max-file-mb=<数字>     允许缓存的单文件上限，0 表示不限制
  --block-kb=<数字>        填充块大小（默认 1024）
  --ttl=<秒>               后端文件校验结果复用时间（默认 60）
  --iterations=<数字>      bench 顺序读取轮数（默认 3）
  --random-ops=<数字>      bench 随机 4KB 读取次数（默认 2000，0 表示跳过）
  --exit-after=<秒>        mount 运行指定秒数后自动卸载（测试用）
  --log-level=<级别>       Debug/Info/Warn/Error
  --log-file=<路径>        日志文件路径
  --no-ram                 关闭 RAM 缓存
  --no-prefetch            关闭首次打开后的整文件后台预取
  --no-validate            关闭打开时的后端变化校验（更快，但可能读到旧缓存）
  --quiet                  不输出周期统计

示例:
  nascache mount --mount=X: --backend=\\NAS\Games --cache=D:\NasCache --ssd-gb=300
  nascache mount --backend=E:\Games --backend=D:\Assets --placement=sequential
  nascache mount --backend=\\NAS\Movies --readonly --backend=E:\Downloads
  nascache warm \SteamLibrary\steamapps\common\SomeGame
  nascache prune --pool-config=D:\cache\nascache.pool.json --apply
""");
        return 0;
    }

    private static int PrintVersion()
    {
        Console.WriteLine($"{ProductName} {ProductVersion}");
        return 0;
    }

    // ---------- 参数与配置 ----------

    private sealed class CliArgs
    {
        public string Command { get; set; } = "mount";
        public string[] Raw { get; set; } = Array.Empty<string>();
        public List<string> Positional { get; } = new();
        public Dictionary<string, string?> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string?>> Repeated { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Has(string name) => Options.ContainsKey(name);

        public string? Get(string name) => Options.TryGetValue(name, out var value) ? value : null;

        /// <summary>取某个可重复选项的全部值（保持出现顺序）。</summary>
        public IEnumerable<string> GetAll(string name) =>
            Repeated.TryGetValue(name, out var list)
                ? list.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!)
                : Enumerable.Empty<string>();
    }

    private static CliArgs ParseArgs(string[] args)
    {
        var cli = new CliArgs { Raw = args };

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (cli.Command == "mount" && cli.Positional.Count == 0 && Commands.Contains(arg))
                    cli.Command = arg.ToLowerInvariant();
                else
                    cli.Positional.Add(arg);
                continue;
            }

            var body = arg[2..];
            string? value;

            var separator = body.IndexOf('=');
            if (separator >= 0)
            {
                value = body[(separator + 1)..];
                body = body[..separator];
            }
            else if (FlagOptions.Contains(body))
            {
                value = null;
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                value = null;
            }

            cli.Options[body] = value;
            if (!cli.Repeated.TryGetValue(body, out var list))
            {
                list = new List<string?>();
                cli.Repeated[body] = list;
            }
            list.Add(value);
        }

        if (cli.Options.ContainsKey("help")) cli.Command = "help";
        return cli;
    }

    private static string PoolConfigPath(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? Environment.CurrentDirectory,
            Path.GetFileNameWithoutExtension(configPath) + ".pool.json");

    /// <summary>解析池配置：池文件优先，其次由 v0.2.x 单后端配置迁移，最后命令行覆盖。</summary>
    private static PoolOptions ResolvePool(CliArgs cli, out string configPath, bool createIfMissing = true)
    {
        configPath = cli.Get("config") ?? Path.Combine(Environment.CurrentDirectory, DefaultConfigName);
        var poolPath = cli.Get("pool-config") ?? PoolConfigPath(configPath);

        PoolOptions pool;
        if (File.Exists(poolPath))
        {
            pool = PoolOptions.Load(poolPath);
        }
        else if (File.Exists(configPath))
        {
            pool = PoolOptions.FromLegacy(CacheOptions.Load(configPath));
        }
        else
        {
            pool = new PoolOptions();
            if (createIfMissing && cli.Command is "mount" or "init")
            {
                pool.Save(poolPath);
                Console.WriteLine($"已生成默认池配置：{poolPath}");
            }
        }

        if (cli.Get("mount") is { } mount) pool.MountPoint = mount;
        if (cli.Get("cache") is { } cache) pool.Cache.CacheDirectory = cache;
        if (cli.Get("ssd-gb") is { } ssd && double.TryParse(ssd, NumberStyles.Float, CultureInfo.InvariantCulture, out var ssdGb))
            pool.Cache.SsdCacheSizeGb = ssdGb;
        if (cli.Get("ram-mb") is { } ram && int.TryParse(ram, out var ramMb))
        {
            pool.Cache.RamCacheSizeMb = ramMb;
            pool.Cache.RamCacheEnabled = ramMb > 0;
        }
        if (cli.Get("ram-max-mb") is { } ramMax && int.TryParse(ramMax, out var ramMaxMb))
            pool.Cache.RamMaxFileSizeMb = ramMaxMb;
        if (cli.Get("max-file-mb") is { } maxFile && double.TryParse(maxFile, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxFileMb))
            pool.Cache.MaxCacheFileSizeMb = maxFileMb;
        if (cli.Get("block-kb") is { } block && int.TryParse(block, out var blockKb))
            pool.Cache.BlockSizeKb = blockKb;
        if (cli.Get("ttl") is { } ttl && int.TryParse(ttl, out var ttlSeconds))
            pool.Cache.ValidateTtlSeconds = ttlSeconds;
        if (cli.Get("log-level") is { } level) pool.Cache.LogLevel = level;
        if (cli.Get("log-file") is { } logFile) pool.Cache.LogFile = logFile;
        if (cli.Has("no-ram")) pool.Cache.RamCacheEnabled = false;
        if (cli.Has("no-prefetch")) pool.Cache.PrefetchOnOpen = false;
        if (cli.Has("no-validate")) pool.Cache.ValidateOnOpen = false;

        if (cli.Get("placement") is { } placement)
        {
            pool.Placement = placement.Equals("mostfree", StringComparison.OrdinalIgnoreCase)
                ? PlacementPolicy.MostFree
                : PlacementPolicy.Sequential;
        }

        if (cli.Get("reserve-gb") is { } reserve &&
            double.TryParse(reserve, NumberStyles.Float, CultureInfo.InvariantCulture, out var reserveGb))
        {
            pool.ReserveBytes = (long)(reserveGb * 1024 * 1024 * 1024);
        }

        if (cli.Get("metadata") is { } metadata) pool.MetadataRoot = metadata;

        var backendArgs = cli.GetAll("backend").SelectMany(v => v.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (backendArgs.Count > 0)
        {
            pool.Backends = backendArgs.Select((path, index) => new BackendOptions
            {
                Id = "b" + (index + 1),
                Path = PathValidator.Normalize(path),
                Kind = BackendClassifier.Detect(path),
                ReadOnly = BackendClassifier.IsVolatile(path),
            }).ToList();
        }

        if (cli.Has("readonly"))
        {
            foreach (var backend in pool.Backends) backend.ReadOnly = true;
        }

        var readOnlyIds = cli.GetAll("readonly-backend").SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(v => v.Trim()).ToList();
        if (readOnlyIds.Count > 0)
        {
            foreach (var backend in pool.Backends)
            {
                if (readOnlyIds.Any(id => string.Equals(id, backend.Id, StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(id, backend.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    backend.ReadOnly = true;
                }
            }
        }

        pool.Normalize();
        ValidateBackends(pool);
        return pool;
    }

    /// <summary>命令行也要守同一条不变式：后端不能与程序目录、缓存目录、其它后端互相包含。</summary>
    private static void ValidateBackends(PoolOptions pool)
    {
        var toolDirectory = AppContext.BaseDirectory;

        foreach (var backend in pool.Backends)
        {
            var context = new PoolOptions
            {
                MountPoint = pool.MountPoint,
                Cache = pool.Cache,
                MetadataRoot = pool.MetadataRoot,
                Backends = pool.Backends.Where(b => !ReferenceEquals(b, backend)).ToList(),
            };

            var result = PathValidator.ValidateBackend(backend.Path, context, toolDirectory);
            if (!result.Ok)
                throw new PoolException(PoolError.InvalidPath, $"{backend.Path}：{result.Message}");
        }
    }

    private static Log CreateLog(CacheOptions options, bool echoToConsole) =>
        new(options.EffectiveLogFile, Log.ParseLevel(options.LogLevel), echoToConsole);

    private static void EnsureLocalCacheDirectory(CacheOptions options, Log log)
    {
        Directory.CreateDirectory(options.CacheDirectory);

        var root = Path.GetPathRoot(Path.GetFullPath(options.CacheDirectory));
        try
        {
            var drive = new DriveInfo(root!);
            if (drive.DriveType == DriveType.Network)
            {
                log.Warn($"缓存目录位于网络盘 {root}，无法起到本地缓存作用");
                Console.Error.WriteLine($"警告：缓存目录 {options.CacheDirectory} 不在本地磁盘上。");
            }
        }
        catch
        {
            // 非盘符根路径（如挂载点）无法判断，忽略
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>非提升进程重新以管理员身份启动自身（仅发布后的 exe 有效，dotnet 宿主下不尝试）。</summary>
    private static bool TryRelaunchElevated(string[] rawArgs)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) ||
            Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(" ", rawArgs.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a)),
            };
            System.Diagnostics.Process.Start(startInfo);
            Console.WriteLine("已请求管理员权限，挂载将在新的管理员窗口中继续。");
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void PrintBanner(PoolOptions pool, string configPath)
    {
        Console.WriteLine($"{ProductName} {ProductVersion} | 配置 {configPath}");
        Console.WriteLine($"{DescribeBackendsPool(pool)} → 挂载 {pool.MountPoint}\\，缓存 {pool.CacheRoot}");
        Console.WriteLine($"策略 {pool.Placement}，预留 {CacheStatsSnapshot.FormatSize(pool.ReserveBytes ?? Placement.MinimumReserveBytes)}，" +
                          $"预取 {pool.Cache.PrefetchOnOpen}，校验 {pool.Cache.ValidateOnOpen}（TTL {pool.Cache.ValidateTtlSeconds}s），" +
                          $"块大小 {pool.Cache.BlockSizeKb} KB");
    }

    private static string DescribeBackendsPool(PoolOptions pool) =>
        pool.Backends.Count == 0
            ? "（未配置后端）"
            : string.Join(" + ", pool.Backends.Select(b => $"{b.Path}{(b.ReadOnly ? "（只读）" : string.Empty)}"));

    private static string DescribeBackends(PoolRouter router) =>
        string.Join(" + ", router.Backends.Select(b =>
            $"{b.Options.DisplayName}{(b.Options.ReadOnly ? "（只读）" : string.Empty)}"));

    /// <summary>把所有后端的统计汇总成一行。</summary>
    private static string DescribePool(PoolRouter router)
    {
        long readOps = 0, readBytes = 0, cacheOps = 0, backendBytes = 0, evictions = 0;
        long cachedBytes = 0, chunkBytes = 0, ramBytes = 0;
        int cachedFiles = 0, chunkCount = 0;

        foreach (var backend in router.Backends)
        {
            var stats = backend.Engine.Stats;
            readOps += stats.ReadOps;
            readBytes += stats.ReadBytes;
            cacheOps += stats.RamOps + stats.SsdOps;
            backendBytes += stats.SmbReadBytes;
            evictions += stats.Evictions;
            cachedBytes += backend.Engine.CachedBytes;
            cachedFiles += backend.Engine.CachedFileCount;
            chunkBytes += backend.Engine.CachedChunkBytes;
            chunkCount += backend.Engine.CachedChunkCount;
            ramBytes += backend.Engine.RamCachedBytes;
        }

        var hitRate = readOps == 0 ? 0 : (double)cacheOps / readOps;

        // 缓存按后端隔离，上限是「每个后端」各自的；这里显示合计并注明每后端配额，
        // 否则 3 个后端会出现「已用 15GB / 上限 5GB」这种看起来算错了的读数。
        var backendCount = Math.Max(1, router.Backends.Count);
        var ssdLimit = router.Options.TotalSsdLimit(backendCount);
        var limitText = ssdLimit == long.MaxValue || ssdLimit <= 0
            ? "不限"
            : CacheStatsSnapshot.FormatSize(ssdLimit) +
              (backendCount > 1 ? $"（每后端 {CacheStatsSnapshot.FormatSize(router.Options.SsdLimitPerBackend)}）" : string.Empty);

        return $"命中率 {hitRate:P1} | 读 {CacheStatsSnapshot.FormatSize(readBytes)} | " +
               $"后端流量 {CacheStatsSnapshot.FormatSize(backendBytes)} | " +
               $"SSD 缓存 {CacheStatsSnapshot.FormatSize(cachedBytes)}/{cachedFiles} 个文件 | " +
               $"块缓存 {CacheStatsSnapshot.FormatSize(chunkBytes)}/{chunkCount} 块 | " +
               $"RAM {CacheStatsSnapshot.FormatSize(ramBytes)} | 淘汰 {evictions} | 上限 {limitText}";
    }

    private static void SavePoolStats(PoolRouter router, string cacheRoot)
    {
        foreach (var backend in router.Backends)
        {
            try
            {
                var dir = Path.Combine(cacheRoot, backend.Id);
                Directory.CreateDirectory(dir);
                backend.Engine.Snapshot().Save(Path.Combine(dir, "stats.json"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 统计落盘失败不影响卸载
            }
        }
    }

    private sealed class DokanLoggerAdapter : DokanNet.Logging.ILogger
    {
        private readonly Log _log;

        public DokanLoggerAdapter(Log log) => _log = log;

        public bool DebugEnabled => _log.MinLevel <= LogLevel.Debug;

        public void Debug(string format, params object[] args) => _log.Debug("dokan: " + SafeFormat(format, args));
        public void Info(string format, params object[] args) => _log.Info("dokan: " + SafeFormat(format, args));
        public void Warn(string format, params object[] args) => _log.Warn("dokan: " + SafeFormat(format, args));
        public void Error(string format, params object[] args) => _log.Error("dokan: " + SafeFormat(format, args));
        public void Fatal(string format, params object[] args) => _log.Error("dokan fatal: " + SafeFormat(format, args));

        public void Dispose()
        {
        }

        private static string SafeFormat(string format, object[] args)
        {
            try
            {
                return args is { Length: > 0 } ? string.Format(format, args) : format;
            }
            catch
            {
                return format;
            }
        }
    }
}
