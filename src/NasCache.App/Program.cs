using System.Globalization;
using System.Text;
using DokanNet;
using NasCache.Core;

namespace NasCache.App;

internal static class Program
{
    private const string ProductName = "NasCache";
    private const string ProductVersion = "v0.2.2";
    private const string DefaultConfigName = "nascache.json";

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "mount", "status", "warm", "purge", "bench", "init", "help", "version",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "readonly", "no-ram", "no-prefetch", "no-validate", "quiet", "help",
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
                _ => Mount(cli),
            };
        }
        catch (DllNotFoundException ex)
        {
            Console.Error.WriteLine($"未找到 Dokan 驱动（{ex.Message}）");
            Console.Error.WriteLine("请以管理员身份安装：.tools\\driver\\DokanSetup-2.3.1.exe，然后重新运行。");
            return 3;
        }
        catch (DokanException ex)
        {
            Console.Error.WriteLine($"Dokan 驱动错误：{ex.Message}");
            Console.Error.WriteLine("请先安装 Dokan 驱动：.tools\\driver\\DokanSetup-2.3.1.exe（需要管理员权限）");
            return 3;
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
        var options = ResolveOptions(cli, out var configPath);
        var log = CreateLog(options, echoToConsole: false);

        if (!IsAdministrator())
        {
            if (TryRelaunchElevated(cli.Raw))
            {
                return 0;
            }

            Console.Error.WriteLine("挂载虚拟盘需要管理员权限（Dokan 驱动要求），请以管理员身份运行。");
            return 2;
        }

        using (log)
        {
            PrintBanner(options, configPath);
            if (!Directory.Exists(options.BackendPath))
            {
                log.Error($"后端路径不可访问：{options.BackendPath}");
                Console.Error.WriteLine($"无法访问后端：{options.BackendPath}");
                Console.Error.WriteLine("请确认后端目录可访问；UNC 路径需确认网络共享已建立会话。");
                return 2;
            }

            var mountPoint = options.MountPoint;
            if (Directory.Exists(mountPoint + "\\"))
            {
                log.Error($"盘符已被占用：{mountPoint}");
                Console.Error.WriteLine($"盘符已被占用：{mountPoint}，可用 --mount=Y: 指定其他盘符。");
                return 2;
            }

            EnsureLocalCacheDirectory(options, log);

            using var engine = new CacheEngine(options, log);
            engine.Initialize();
            engine.OnStats = snapshot =>
            {
                if (cli.Has("quiet")) return;
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {snapshot.ToConsoleLine()}");
            };

            var fileSystem = new DokanFileSystem(engine, options, log);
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
                Console.WriteLine($"已挂载 {mountPoint}\\ → {options.BackendPath}");
                Console.WriteLine($"缓存目录 {options.CacheDirectory}，SSD 上限 {options.SsdCacheSizeGb:0.#} GB，RAM 缓存 {(options.RamCacheEnabled ? options.RamCacheSizeMb + " MB" : "关闭")}");
                Console.WriteLine("按 Ctrl+C 卸载并退出。");

                var exitAfterSeconds = ParseInt(cli.Get("exit-after"), 0);
                var deadline = exitAfterSeconds > 0 ? DateTime.UtcNow.AddSeconds(exitAfterSeconds) : DateTime.MaxValue;
                if (exitAfterSeconds > 0)
                {
                    Console.WriteLine($"{exitAfterSeconds} 秒后自动卸载（--exit-after）。");
                }

                while (!stop.IsSet && instance.IsFileSystemRunning() && DateTime.UtcNow < deadline)
                {
                    stop.Wait(500);
                }
            }

            var final = engine.Snapshot();
            final.Save(Path.Combine(options.CacheDirectory, "stats.json"));
            Console.WriteLine($"已卸载。{final.ToConsoleLine()}");
            log.Info($"运行结束。{final.ToConsoleLine()}");
            return 0;
        }
    }

    private static int Status(CliArgs cli)
    {
        var options = ResolveOptions(cli, out var configPath);
        var statsPath = Path.Combine(options.CacheDirectory, "stats.json");
        var snapshot = CacheStatsSnapshot.TryLoad(statsPath);

        Console.WriteLine($"{ProductName} {ProductVersion}");
        Console.WriteLine($"配置文件：{configPath}");
        Console.WriteLine($"后端：{options.BackendPath}");
        Console.WriteLine($"挂载点：{options.MountPoint}");
        Console.WriteLine($"缓存目录：{options.CacheDirectory}");
        Console.WriteLine($"SSD 上限：{options.SsdCacheSizeGb:0.#} GB | RAM：{(options.RamCacheEnabled ? options.RamCacheSizeMb + " MB" : "关闭")}");

        if (snapshot == null)
        {
            Console.WriteLine($"暂无运行统计（{statsPath} 不存在，虚拟盘可能尚未挂载过）。");
            return 0;
        }

        Console.WriteLine($"统计时间：{snapshot.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine(snapshot.ToConsoleLine());
        Console.WriteLine($"读取：{snapshot.ReadOps} 次 / {CacheStatsSnapshot.FormatSize(snapshot.ReadBytes)} | " +
                          $"后端读取 {snapshot.SmbReadOps} 次 / {CacheStatsSnapshot.FormatSize(snapshot.NetworkReadBytes)}");
        Console.WriteLine($"写入：{snapshot.Writes} 次 / {CacheStatsSnapshot.FormatSize(snapshot.WriteBytes)} | " +
                          $"失效 {snapshot.Invalidations} | 淘汰 {snapshot.Evictions} / {CacheStatsSnapshot.FormatSize(snapshot.EvictedBytes)}");
        return 0;
    }

    private static int Warm(CliArgs cli)
    {
        var options = ResolveOptions(cli, out _);
        var target = cli.Positional.FirstOrDefault() ?? "\\";
        using var log = CreateLog(options, echoToConsole: true);

        if (!Directory.Exists(options.BackendPath))
        {
            Console.Error.WriteLine($"后端路径不可访问：{options.BackendPath}");
            return 2;
        }

        EnsureLocalCacheDirectory(options, log);
        using var engine = new CacheEngine(options, log);
        engine.Initialize();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            Console.WriteLine("正在停止预热...");
        };

        Console.WriteLine($"开始预热 {target} → {options.CacheDirectory}");
        var lastReport = DateTime.UtcNow;
        try
        {
            var result = CacheWarmer.Warm(engine, options.BackendPath, target, cts.Token, message =>
            {
                if ((DateTime.UtcNow - lastReport).TotalSeconds < 1) return;
                lastReport = DateTime.UtcNow;
                Console.WriteLine(message);
            });

            var skipped = result.SkippedFiles > 0
                ? $"，跳过 {result.SkippedFiles} 个大文件（{CacheStatsSnapshot.FormatSize(result.SkippedBytes)}）"
                : string.Empty;
            Console.WriteLine($"预热完成：{result.Files} 个文件，{CacheStatsSnapshot.FormatSize(result.Bytes)}{skipped}，耗时 {result.Elapsed.ToString(@"mm\:ss")}");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("已取消。");
        }

        return 0;
    }

    private static int Purge(CliArgs cli)
    {
        var options = ResolveOptions(cli, out _);
        using var log = CreateLog(options, echoToConsole: false);
        using var engine = new CacheEngine(options, log);
        engine.Initialize();
        engine.Purge();
        Console.WriteLine($"已清空缓存目录：{options.CacheDirectory}");
        return 0;
    }

    /// <summary>对单个文件做顺序与随机读基准，用于验收「首次读后端 / 再次读本地缓存」的效果。</summary>
    private static int Bench(CliArgs cli)
    {
        var options = ResolveOptions(cli, out _);
        var target = cli.Positional.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(target))
        {
            Console.Error.WriteLine("用法：nascache bench <虚拟文件路径> [--iterations=3] [--random-ops=2000]");
            return 2;
        }

        var virtualPath = target.Replace('/', '\\');
        if (!virtualPath.StartsWith('\\')) virtualPath = "\\" + virtualPath;
        var backendPath = options.BackendPath.TrimEnd('\\') + virtualPath;
        if (!File.Exists(backendPath))
        {
            Console.Error.WriteLine($"后端不存在该文件：{backendPath}");
            return 2;
        }

        var iterations = Math.Max(1, ParseInt(cli.Get("iterations"), 3));
        var randomOps = Math.Max(0, ParseInt(cli.Get("random-ops"), 2000));

        using var log = CreateLog(options, echoToConsole: false);
        EnsureLocalCacheDirectory(options, log);
        using var engine = new CacheEngine(options, log);
        engine.Initialize();

        var fileLength = new FileInfo(backendPath).Length;
        Console.WriteLine($"基准文件：{virtualPath}（{CacheStatsSnapshot.FormatSize(fileLength)}）");

        var buffer = new byte[64 * 1024];
        for (var pass = 1; pass <= iterations; pass++)
        {
            var before = engine.Stats;
            var ramBefore = before.RamOps;
            var ssdBefore = before.SsdOps;
            var smbBefore = before.SmbOps;

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            long bytes = 0;
            using (var handle = engine.OpenRead(virtualPath, backendPath))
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

            var stats = engine.Stats;
            var tier = stats.RamOps > ramBefore ? "RAM"
                : stats.SsdOps > ssdBefore ? "SSD"
                : stats.SmbOps > smbBefore ? "后端"
                : "?";
            var seconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 1e-6);
            Console.WriteLine($"顺序读取 第 {pass} 轮：{CacheStatsSnapshot.FormatSize(bytes)} / {stopwatch.ElapsedMilliseconds} ms = {bytes / 1024d / 1024d / seconds:0.0} MB/s（来源 {tier}）");
        }

        if (randomOps > 0 && fileLength > 8192)
        {
            using var handle = engine.OpenRead(virtualPath, backendPath);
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

        Console.WriteLine(engine.Snapshot().ToConsoleLine());
        return 0;
    }

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static int Init(CliArgs cli)
    {
        var options = ResolveOptions(cli, out var configPath, createIfMissing: false);
        options.Save(configPath);
        Console.WriteLine($"已写入配置：{configPath}");
        return 0;
    }

    private static int PrintHelp()
    {
        Console.WriteLine($"""
{ProductName} {ProductVersion} - 慢速目录缓存加速虚拟盘

用法:
  nascache mount   [选项]           挂载虚拟盘（默认命令，常驻运行）
  nascache status  [选项]           查看最近一次运行的缓存/网络统计
  nascache warm <虚拟路径> [选项]   预热：把指定目录整树读入缓存
  nascache bench <虚拟文件> [选项]  对单个文件测试顺序/随机读取性能
  nascache purge   [选项]           清空 SSD 缓存
  nascache init    [选项]           生成默认配置文件

选项:
  --config=<路径>        配置文件路径（默认当前目录 nascache.json）
  --mount=<X:>           虚拟盘符
  --backend=<路径>       后端存储，支持 \\NAS\Share 或本地目录
  --cache=<路径>         SSD 缓存目录（必须在本地磁盘）
  --ssd-gb=<数字>        SSD 缓存容量上限，0 表示不限制
  --ram-mb=<数字>        RAM 缓存容量，0 表示关闭
  --ram-max-mb=<数字>    允许进入 RAM 的单文件上限
  --max-file-mb=<数字>   允许缓存的单文件上限，0 表示不限制
  --block-kb=<数字>      填充块大小（默认 1024）
  --ttl=<秒>             后端文件校验结果复用时间（默认 60）
  --iterations=<数字>    bench 顺序读取轮数（默认 3）
  --random-ops=<数字>    bench 随机 4KB 读取次数（默认 2000，0 表示跳过）
  --exit-after=<秒>      mount 运行指定秒数后自动卸载（测试/定时任务用）
  --log-level=<级别>     Debug/Info/Warn/Error
  --log-file=<路径>      日志文件路径
  --no-ram               关闭 RAM 缓存
  --no-prefetch          关闭首次打开后的整文件后台预取
  --no-validate          关闭打开时的后端变化校验（更快，但可能读到旧缓存）
  --readonly             只读模式（拒绝写入）

示例:
  nascache mount --mount=X: --backend=\\NAS\Games --cache=D:\NasCache --ssd-gb=300
  nascache mount --mount=X: --backend=E:\Games --cache=D:\NasCache --ssd-gb=300
  nascache warm \SteamLibrary\steamapps\common\SomeGame --cache=D:\NasCache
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

        public bool Has(string name) => Options.ContainsKey(name);

        public string? Get(string name) => Options.TryGetValue(name, out var value) ? value : null;

        public bool GetBool(string name, bool fallback)
        {
            if (!Options.TryGetValue(name, out var value)) return fallback;
            return value == null || !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }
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
            var separator = body.IndexOf('=');
            if (separator >= 0)
            {
                cli.Options[body[..separator]] = body[(separator + 1)..];
                continue;
            }

            if (FlagOptions.Contains(body))
            {
                cli.Options[body] = null;
                continue;
            }

            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                cli.Options[body] = args[++i];
            }
            else
            {
                cli.Options[body] = null;
            }
        }

        if (cli.Options.ContainsKey("help")) cli.Command = "help";
        return cli;
    }

    private static CacheOptions ResolveOptions(CliArgs cli, out string configPath, bool createIfMissing = true)
    {
        configPath = cli.Get("config") ?? Path.Combine(Environment.CurrentDirectory, DefaultConfigName);
        CacheOptions options;
        if (File.Exists(configPath))
        {
            options = CacheOptions.Load(configPath);
        }
        else
        {
            options = new CacheOptions();
            if (createIfMissing && cli.Command is "mount" or "init")
            {
                options.Save(configPath);
                Console.WriteLine($"已生成默认配置文件：{configPath}");
            }
        }

        if (cli.Get("mount") is { } mount) options.MountPoint = mount;
        if (cli.Get("backend") is { } backend) options.BackendPath = backend;
        if (cli.Get("cache") is { } cache) options.CacheDirectory = cache;
        if (cli.Get("ssd-gb") is { } ssd && double.TryParse(ssd, NumberStyles.Float, CultureInfo.InvariantCulture, out var ssdGb))
            options.SsdCacheSizeGb = ssdGb;
        if (cli.Get("ram-mb") is { } ram && int.TryParse(ram, out var ramMb))
        {
            options.RamCacheSizeMb = ramMb;
            options.RamCacheEnabled = ramMb > 0;
        }
        if (cli.Get("ram-max-mb") is { } ramMax && int.TryParse(ramMax, out var ramMaxMb))
            options.RamMaxFileSizeMb = ramMaxMb;
        if (cli.Get("max-file-mb") is { } maxFile && double.TryParse(maxFile, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxFileMb))
            options.MaxCacheFileSizeMb = maxFileMb;
        if (cli.Get("block-kb") is { } block && int.TryParse(block, out var blockKb))
            options.BlockSizeKb = blockKb;
        if (cli.Get("ttl") is { } ttl && int.TryParse(ttl, out var ttlSeconds))
            options.ValidateTtlSeconds = ttlSeconds;
        if (cli.Get("log-level") is { } level) options.LogLevel = level;
        if (cli.Get("log-file") is { } logFile) options.LogFile = logFile;
        if (cli.Has("no-ram")) options.RamCacheEnabled = false;
        if (cli.Has("no-prefetch")) options.PrefetchOnOpen = false;
        if (cli.Has("no-validate")) options.ValidateOnOpen = false;
        if (cli.Has("readonly")) options.ReadOnly = true;

        options.Normalize();
        return options;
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

    private static void PrintBanner(CacheOptions options, string configPath)
    {
        Console.WriteLine($"{ProductName} {ProductVersion} | 配置 {configPath}");
        Console.WriteLine($"后端 {options.BackendPath} → 挂载 {options.MountPoint}\\，缓存 {options.CacheDirectory}");
        Console.WriteLine($"预取 {options.PrefetchOnOpen}，校验 {options.ValidateOnOpen}（TTL {options.ValidateTtlSeconds}s），块大小 {options.BlockSizeKb} KB");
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
