# NasCache

> 把 SMB/NAS 共享或本地机械硬盘上的游戏库、素材库变成「本地 SSD 速度」的 Windows 透明缓存虚拟盘。

NasCache 基于 [Dokan](https://github.com/dokan-dev/dokany) 把慢速后端目录映射成本地盘符（默认 `X:`），并在本地做 RAM + SSD 两级缓存。典型后端包括 SMB/NAS 网络共享、本地 HDD、外接硬盘等；游戏和素材库的随机 IO 瓶颈主要来自大量小文件，本项目把这类读取变成本地命中。大文件顺序读默认直通后端，不做无意义的整包缓存。

当前版本：**v0.2.2（开发中）**

## 功能特性

- **通用后端目录**：支持 `\\NAS\Share` UNC 路径，也支持 `E:\Games` 这类本地 HDD / 外接盘目录。
- **透明虚拟盘**：通过 Dokan 挂载，任意程序从 `X:` 读写，无需修改游戏或启动器。
- **小文件整文件缓存**：≤ 单文件上限（默认 64MB）的文件首次打开后整文件落到本地 SSD，后续随机读全部本地命中。
- **大文件块级缓存**：超过上限的文件不做整包缓存，只把「被反复随机访问」的 1MB 块落到 SSD，块级 LRU 淘汰；顺序读完全不落盘，避免污染缓存。
- **RAM 一级缓存**：小文件在 SSD 上被重复命中后提升进内存；大文件的块在 SSD 上被命中 ≥ 3 次后同样提升进内存，命中即零磁盘 IO。
- **内存池共享**：整文件与热块共用一个 RAM 上限，按最近访问做全局 LRU，热点自然留在内存。
- **后台整文件预取**：首次打开时后台顺序填充，读取按块等待，不阻塞在整文件下载上。
- **失效与校验**：基于「文件长度 + 最后写入时间」校验后端版本，有 TTL 复用；写入/删除/重命名立即让对应缓存失效。
- **目录预热**：按目录把整棵树读入缓存，自动跳过超过单文件上限的大文件。
- **可视化与 CLI**：WinForms 控制面板（托盘、开机自启、高级设置、命中率曲线）与命令行两种形态。
- **可观测**：命中率、打开命中率、后端回源流量、SSD/RAM/块缓存占用、淘汰量等统计实时落盘。

## 适用场景

- **SMB / NAS 游戏库**：多客户端共享、网络延迟高、随机小文件多，收益最明显。
- **本地 HDD 机械硬盘目录**：反复启动游戏、加载素材、开发构建缓存或读取大量小文件时，可以减少磁头寻道和重复读取。
- **外接硬盘 / 移动硬盘**：后端介质较慢且访问模式重复时同样适用。
- **不适合的场景**：一次性大文件顺序读、后端本身是 NVMe SSD、源文件频繁被外部改写且无法接受 TTL 内旧数据。

> 本地 HDD 场景建议把缓存目录放到 SSD；如果后端和缓存目录都在同一块 HDD 上，加速效果会明显下降，主要只剩 RAM 缓存收益。

## 工作原理

```mermaid
flowchart LR
    A[程序读取 X:] --> B[Dokan 虚拟盘]
    B --> C{RAM 命中?}
    C -->|是| D[内存返回]
    C -->|否| E{SSD 整文件命中?}
    E -->|是| D
    E -->|否| F{大于单文件上限?}
    F -->|否| G[边读边填充<br/>整文件落 SSD]
    F -->|是| H[按块读取<br/>重复随机访问的块落 SSD]
    G --> I[(后端目录<br/>SMB / 本地 HDD)]
    H --> I
```

- 小文件：首次打开 `FillSession` 在后台顺序预取整个文件，1MB 块逐步落盘，拼满后提交为一个 SSD 对象。
- 大文件：`ChunkedReadHandle` 逐块读取；只有「非顺序且之前也被非顺序访问过」的块才会整块拉取并异步写入块缓存，因此顺序加载不会产生任何缓存写入。
- RAM 档：小文件在 SSD 上累计命中 ≥ 2 次后异步提升进内存；大文件的块在 SSD 上累计命中 ≥ 3 次后也会异步提升进内存。两者共用一个内存池并按最近访问做全局 LRU，顺序读永远不会触发提升。

## 项目结构

```
NasCache.sln
├─ src/
│  ├─ NasCache.Core/     缓存引擎：SsdCacheStore、ChunkCacheStore、FillSession、RamCacheStore、统计
│  ├─ NasCache.App/      Dokan 文件系统实现 + 命令行入口
│  └─ NasCache.Gui/      WinForms 控制面板
├─ tests/
│  ├─ NasCache.Core.Tests/   缓存引擎、块缓存、预热、统计测试
│  └─ NasCache.App.Tests/    Dokan 层参数与路径处理测试
└─ scripts/
   ├─ install-dokan.ps1   安装 Dokan 驱动（缺失时自动下载）
   └─ mount-selftest.ps1  挂载 + 读取正确性/缓存命中自测
```

## 环境要求

- Windows 10 / 11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Dokan 2.3.1.1000](https://github.com/dokan-dev/dokany/releases/tag/v2.3.1.1000)（挂载虚拟盘的前置驱动）
- 管理员权限（Dokan 挂载所需，GUI 的 manifest 已声明 `requireAdministrator`）

> 仓库不提交本地 SDK（`.dotnet/`）、NuGet 包缓存（`.packages/`）、Dokan 安装包（`.tools/`）和构建产物（`dist/`、`bin/`、`obj/`），详见 [.gitignore](.gitignore)。

## 构建与测试

```powershell
dotnet build NasCache.sln -c Release
dotnet test  NasCache.sln
```

发布单文件可执行程序：

```powershell
# 命令行版
dotnet publish src\NasCache.App\NasCache.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -o dist\nascache

# GUI 版
dotnet publish src\NasCache.Gui\NasCache.Gui.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -o dist\nascache-gui
```

项目会自动把 `C:\Program Files\Dokan\Dokan Library-2.3.1\dokan2.dll` 复制到输出目录；如果未安装 Dokan，该项会被跳过（挂载会失败）。

## 快速开始

1. 安装 Dokan：

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\install-dokan.ps1
   ```

2. 启动 GUI（会请求管理员权限）：运行 `dist\nascache-gui\nascache-ui.exe`。
3. 选择后端目录（UNC 网络共享或本地 HDD 目录）、本地缓存目录、SSD/RAM 容量，点击「挂载」。
4. 从 `X:` 打开文件即可，缓存状态与命中率会实时刷新。

> 后端建议直接填 UNC 路径（如 `\\NAS\Games`）或本地绝对路径（如 `E:\Games`）。提权后的进程看不到当前用户映射的网络盘符，GUI 会自动把选中的映射盘解析成 UNC；本地 HDD 路径不受影响。

## 命令行用法

```text
nascache mount   [选项]           挂载虚拟盘（默认命令，常驻运行）
nascache status  [选项]           查看最近一次运行的缓存/后端统计
nascache warm <虚拟路径> [选项]   预热：把指定目录整树读入缓存
nascache bench <虚拟文件> [选项]  对单个文件测试顺序/随机读取性能
nascache purge   [选项]           清空 SSD 缓存
nascache init    [选项]           生成默认配置文件
```

常用示例：

```powershell
# 挂载 SMB/NAS 后端：把 \\NAS\Games 映射成 X:，SSD 缓存上限 300GB
nascache mount --mount=X: --backend=\\NAS\Games --cache=D:\NasCache --ssd-gb=300

# 挂载本地 HDD 后端：把 E:\Games 映射成 X:，缓存放到 SSD
nascache mount --mount=X: --backend=E:\Games --cache=D:\NasCache --ssd-gb=300

# 预热某个游戏目录（自动跳过超过单文件上限的大文件）
nascache warm \SteamLibrary\steamapps\common\SomeGame --cache=D:\NasCache

# 查看统计
nascache status --cache=D:\NasCache

# 测试单文件顺序/随机读性能
nascache bench \games\sample.bin --cache=D:\NasCache --iterations=3 --random-ops=2000
```

常用参数：

| 参数 | 说明 |
| --- | --- |
| `--config=<路径>` | 配置文件路径，默认当前目录 `nascache.json` |
| `--mount=<X:>` | 虚拟盘符 |
| `--backend=<路径>` | 后端存储，支持 `\\NAS\Share` 或本地目录 |
| `--cache=<路径>` | SSD 缓存目录，必须位于本地磁盘 |
| `--ssd-gb=<数字>` | SSD 缓存容量上限，`0` 表示不限制 |
| `--ram-mb=<数字>` | RAM 缓存容量，`0` 表示关闭 |
| `--ram-max-mb=<数字>` | 允许进入 RAM 的单文件上限 |
| `--max-file-mb=<数字>` | 允许整文件缓存的单文件上限，`0` 表示不限制 |
| `--block-kb=<数字>` | 填充块 / 大文件块缓存大小，默认 1024 |
| `--ttl=<秒>` | 后端文件校验结果复用时间，默认 60 |
| `--exit-after=<秒>` | 运行指定秒数后自动卸载（测试/定时任务用） |
| `--no-ram` / `--no-prefetch` / `--no-validate` / `--readonly` | 关闭对应能力 |

## 本地 HDD 与 SMB 对比测试

可以用现有 `bench` 命令对同一份相对路径的文件做 A/B 测试：

```powershell
# 准备两份配置
nascache init --config=smb.json --backend=\\NAS\Games --cache=D:\NasCache
nascache init --config=hdd.json --backend=E:\Games --cache=D:\NasCache

# 分别在两种后端上测试同一相对路径文件
nascache bench \games\sample.bin --config=smb.json --iterations=3 --random-ops=2000
nascache bench \games\sample.bin --config=hdd.json --iterations=3 --random-ops=2000
```

观察两组输出中的「顺序读取来源」和「随机 4KB 读取平均耗时」：

- 第 1 轮通常显示来源为「后端」，代表冷读；
- 第 2、3 轮如果显示 RAM/SSD，代表重复访问走缓存；
- 本地 HDD 的收益通常在小文件、重复读和随机读上更明显；SMB/NAS 的收益通常还包含减少网络往返。

## 配置项

配置保存在 `nascache.json`（CLI）或 `%ProgramData%\NasCache\ui-config.json`（GUI），字段与默认值：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `MountPoint` | `X:` | 虚拟盘符 |
| `BackendPath` | `\\NAS\Games` | 后端目录，支持 UNC 网络共享或本地 HDD 目录 |
| `CacheDirectory` | `D:\NasCache` | 本地 SSD 缓存目录 |
| `SsdCacheSizeGb` | `5` | SSD 缓存上限，整文件与块缓存共用 |
| `RamCacheEnabled` | `true` | 是否启用 RAM 一级缓存 |
| `RamCacheSizeMb` | `1024` | RAM 缓存上限 |
| `RamMaxFileSizeMb` | `64` | 允许提升进 RAM 的单文件上限 |
| `RamChunkPromoteHits` | `3` | 大文件块在 SSD 上被命中多少次后提升进 RAM，`0` 表示不提升 |
| `MaxCacheFileSizeMb` | `64` | 超过该大小不做整文件缓存，改走块缓存 |
| `PrefetchOnOpen` | `true` | 首次打开后是否后台整文件预取 |
| `BlockSizeKb` | `1024` | 填充块 / 块缓存大小 |
| `BackendReadConcurrency` | `4` | 单文件填充并发回源数 |
| `ValidateOnOpen` | `true` | 打开时校验后端文件是否变化 |
| `ValidateTtlSeconds` | `60` | 校验结果复用秒数 |
| `ServeStaleWhenBackendUnavailable` | `true` | 后端暂时不可达时继续用已有缓存 |
| `ReadOnly` | `false` | 只读模式，拒绝所有写入 |
| `LogLevel` | `Info` | `Debug` / `Info` / `Warn` / `Error` |
| `StatsIntervalSeconds` | `10` | 统计刷新间隔 |

> 容量建议：**SSD 上限 ≥ 内存上限 × 5**（默认 1GB 内存 / 5GB SSD）。内存负责最热的一层，SSD 需要更大的空间容纳热数据的长尾；比例低于 1:5 时热块容易被挤出 SSD，命中率会下降。

## 缓存目录结构

```
<cache>/
├─ objects/<xx>/<key>.blob      # 小文件整文件数据
├─ objects/<xx>/<key>.json      # 小文件元数据（版本、访问时间）
├─ chunks/<xx>/<key>.json       # 大文件版本信息
├─ chunks/<xx>/<key>/<n>.bin    # 大文件块数据
├─ temp/                        # 写入临时文件
├─ logs/nascache.log            # 运行日志
└─ stats.json                   # 统计快照
```

## 统计指标

| 指标 | 含义 |
| --- | --- |
| 命中率 `HitRate` | 本地（RAM + SSD 整文件 + SSD 块）服务字节数 / 总读取字节数 |
| 打开命中率 `OpenHitRate` | 打开文件时已有缓存的次数 / 总打开次数 |
| 后端回源流量 `NetworkReadBytes` | 实际从后端读取的字节数（含预取与块填充） |
| SSD 已用 | 整文件缓存 + 块缓存占用 |
| RAM 已用 | 内存档缓存占用 |
| 淘汰 | SSD 容量超限时被淘汰的条目数与字节数 |

## 已知限制

- **写入直通**：写入直接落后端并让对应缓存失效，没有写回缓存，写入性能仍取决于后端介质或网络。
- **大文件只缓存热块**：顺序读取不会进入块缓存；随机小读首次命中时最多带来一个块（默认 1MB）的读放大。
- **RAM 档范围**：只有真正被反复命中的数据才会进内存（小文件 ≥ 2 次、热块 ≥ 3 次 SSD 命中），冷数据始终留在 SSD。
- **缓存目录必须是本地磁盘**，放在网络盘上会失去意义；本地 HDD 后端建议搭配 SSD 缓存目录。
- **版本校验**依赖文件长度与最后写入时间，后端文件被原地改写且时间戳未变时无法感知。
- **挂载需要管理员权限**，提权进程访问 UNC 后端时建议使用 UNC 路径而非映射盘符。

## 常见问题

**本地机械硬盘能用吗？**
能。GUI 和 CLI 都支持把本地 HDD 目录作为后端。第一次读取仍走 HDD，重复读取才可能命中 RAM/SSD。缓存目录最好放在 SSD；如果缓存也放在同一块 HDD，收益会明显变小。

**从 `X:` 启动游戏提示缺少 dll？**
先确认虚拟盘处于挂载状态，并且是从 `X:` 而不是后端原始路径启动；缺少的 dll 需要能通过同一虚拟盘访问到。

**命中率很低？**
首次运行全是冷数据，命中率会随重复访问逐步上升；SSD 上限过小会导致热数据被反复淘汰，可以调大 `SsdCacheSizeGb`。

**缓存目录占满磁盘？**
在 GUI 中「清空缓存」，或直接删除 `<cache>/objects`、`<cache>/chunks`；也可以调小 `SsdCacheSizeGb` 让 LRU 自动淘汰。

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 开源。
