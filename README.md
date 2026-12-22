# NasCache

> 多路径聚合缓存加速存储工具：把分散在多个慢速目录（SMB/NAS、本地机械硬盘、移动硬盘）里的内容合成一个盘符，并给它们加上 RAM + SSD 两级缓存。

NasCache 基于 [Dokan](https://github.com/dokan-dev/dokany) 把多个后端目录聚合成一个本地盘符（默认 `X:`）。每个后端各自维护一套缓存，缓存层负责把重复读取变成本地命中。

- **聚合**：多个目录合成一个命名空间，文件按策略落到其中一个后端，**绝不做块级切分**。
- **可逆**：卸载后后端就是普通文件夹，没有私有格式；两个后端可以手工合并成一份完整数据。
- **加速**：小文件整文件缓存、大文件块级缓存、RAM 一级缓存，多后端共用缓存根目录。

当前版本：**v0.4.1**

## 下载

到 [Releases](https://github.com/xymumu-123/NasCache/releases) 页面下载对应版本，解压即用（免安装、自带 .NET 运行时）：

| 文件 | 说明 |
| --- | --- |
| `nascache-0.4.1-gui-win-x64.zip` | 图形界面版，解压后双击 `nascache-ui.exe` |
| `nascache-0.4.1-cli-win-x64.zip` | 命令行版，解压后运行 `nascache.exe` |

> **请勿使用 v0.3.0**：该版本在多路径聚合下「不改设置直接挂载」会长时间无响应，且改过后端路径后旧路径的文件仍会显示。v0.3.1 是修复过程中的内部构建，未单独发布。请直接使用 v0.4.1。

首次使用先安装 [Dokan 2.3.1.1000](https://github.com/dokan-dev/dokany/releases/tag/v2.3.1.1000) 驱动，否则无法挂载虚拟盘。GUI 需要管理员权限（挂载 Dokan 必需，已写进 manifest）。

## 功能特性

- **多后端聚合**：任意数量、任意顺序的后端目录合成一个盘符，可混合本地磁盘、移动硬盘、SMB/NAS 共享。
- **两种放置策略**：`顺序填充`（默认，按列表顺序填满一个再用下一个）/ `选剩余最多`（按字节均衡）。只在**创建文件**时决策一次，文件落地后绝不迁移。
- **目录树镜像 + 文件不重合**：任意相对路径在聚合盘里只对应一个后端的一个文件。因此缓存 key、失效逻辑都不需要特殊处理，也能在卸载后手工合并。
- **每后端独立只读/读写**：只读后端只提供读，不参与放置。网络共享和 USB 移动硬盘**默认只读**，改成读写需要确认风险。
- **易失性识别**：UNC / 映射网络盘 / USB 移动硬盘会被自动识别（USB 靠总线类型判断，不依赖 `DriveType`）。
- **健康心跳**：每秒探测后端，连续失败且超过 3 秒判定离线，状态条与日志会提示；离线时写入**明确报错**，不静默吞掉。探测由单独一个线程串行执行、每个后端同时只有一个在飞，并且**有超时窗口**（默认等于探测间隔）——网络路径上 `Directory.Exists` 可能阻塞几分钟，没有超时就会既判不出离线、又把线程堆满。
- **小文件整文件缓存**：不超过「整文件缓存上限」（默认 64MB）的文件首次打开后整文件落到本地 SSD，后续随机读全部本地命中。
- **大文件块级缓存**：超过上限的文件只把「被反复随机访问」的 1MB 块落到 SSD；顺序读完全不落盘。
- **统一缓存淘汰**：整文件缓存与块缓存共用同一个 SSD 上限、同一条 LRU 队列——谁最久没被**读到**（不是只算打开那一刻）谁先被淘汰，不再让块无条件给整文件让位；进来多少腾多少，淘汰在后台线程完成，不拖慢正在进行的读写。
- **RAM 一级缓存**：小文件在 SSD 上被重复命中后提升进内存；大文件热块在 SSD 命中 ≥ 3 次后同样提升，命中即零磁盘 IO。不超过「进内存的文件上限」（默认 16MB）的文件才会整份进内存。
- **访问画像**：挂载盘上的所有真实读取统一记成**一份**画像（文件级 + 块级，每条记录内附进程归属小表），提供 **整体 / 按文件夹 / 按进程** 三种查看维度；用 4KB 页位图统计热块的有效覆盖与利用率（不落盘），按维度给出块大小建议（**只建议，不自动修改**）。保存在 `<缓存根>\profiles\v1\profile.jsonl`，默认上限 20 万文件 / 50 万块 / 512MB、90 天无访问清理、后台每 60 秒落盘，不改动淘汰逻辑。
- **画像导出 / 导入**：三维度导出为明文 `.ncp.jsonl`（快照、单文件 ≤256MB）；整体/文件夹带 `machineId` 仅限本机使用，进程导出只保留目标进程归属、**可分享**给其他 NasCache 用户导入。导入**仅补充本地缺失**的文件/块/归属小项与进程汇总，不覆盖已有统计、不改归属进程名；文件已更新时只补归属不补块；导入行距导入时间超 90 天时只导入统计、热度清零；坏行跳过并计数。
- **按画像预热（手动触发）**：在第五页签或 CLI 按文件夹 / 进程 / 已启用目标（勾选 `Targets[].Enabled`）手动预热；先校验后端文件长度与最后写入时间，已更新/缺失/空文件跳过；小文件整文件缓存、大文件只把画像记录的热块按字节区间映射到当前块大小后读入块缓存；已缓存跳过；预热句柄不绑定画像，不计入任何访问统计、不改热度。
- **目录预热、失效校验、可观测统计**、WinForms 控制面板（五页签）与 CLI 两种形态。

## 适用场景

- **一个盘装下分散的库**：游戏/素材分在多块盘上，整个游戏目录不必放进同一块盘。放置是**逐个文件**决策的（顺序填满一块再用下一块，或按剩余空间最多均衡分摊），只要游戏里每个单独文件都放得进某一个后端，各盘加起来够就能装下（注意：不能把单个超大文件拆到两个后端）。
- **SMB / NAS 游戏库**：多客户端共享、网络延迟高、随机小文件多，收益最明显。
- **本地 HDD 目录**：反复启动游戏、加载素材、开发构建缓存，可减少磁头寻道和重复读取。
- **不适合**：一次性大文件顺序读、后端本身是 NVMe SSD、需要跨盘条带（RAID-0 式分块）的场景。

> 本地 HDD 场景建议把缓存目录放到 SSD；如果后端和缓存目录在同一块 HDD 上，加速效果会明显下降，主要只剩 RAM 缓存收益。

## 工作原理

```mermaid
flowchart LR
    A[程序读取 X:] --> B[Dokan 聚合层]
    B --> C{索引里有这个路径?}
    C -->|目录| D[只查索引<br/>后端离线也能看到目录]
    C -->|文件| E[定位所属后端]
    E --> F{RAM 命中?}
    F -->|是| G[内存返回]
    F -->|否| H{SSD 整文件命中?}
    H -->|是| G
    H -->|否| I{大于单文件上限?}
    I -->|否| J[边读边填充<br/>整文件落 SSD]
    I -->|是| K[按块读取<br/>热块落 SSD]
    J --> L[(所属后端<br/>SMB / HDD / USB)]
    K --> L
```

### 聚合层怎么工作

1. **索引是权威**：`index.jsonl` 记录「相对路径 → 后端」，同时维护目录树。目录语义完全在索引里，物理后端**不会**预先创建空目录，所以后端离线时目录依然可见，也不会残留空壳。
2. **挂载不扫描**：索引缺失的部分在后台补齐，界面照常可用；浏览到还没扫过的目录时，只现场枚举那一个目录（每个在线后端一次往返）。所以挂载耗时与文件数、目录数无关，SMB 上也不会卡住界面。
3. **实体路径 = 后端根 + 相对路径**：所以整份索引可以从后端内容完整重建（`nascache rebuild`），索引丢了不会丢数据。
4. **放置只发生一次**：新文件按策略选后端，选完就固定；写满不会自动搬到另一个后端，只会返回「磁盘已满」。
5. **缓存按后端隔离**：每个后端一个 `CacheEngine`，共用缓存根目录但分子目录，避免互相挤占。

> 「已枚举」是按「后端 × 目录」记账并持久化的。因此中断的补齐可以从断点续扫，掉线的后端不会被误判成「空目录」，它的文件也不会被别的后端顶替。

## 风险提示与使用范围

- 网络路径受网络状况与服务端状态影响，其稳定性不等同于本地磁盘。
- **强烈建议**把 SMB / USB 后端配置为「只读后端」。只读模式下后端仅作为数据来源，掉线只表现为暂时读不到，不会产生写入风险。
- 若在读写模式下使用 SMB / USB 后端，请自行确保网络与设备稳定可靠。因后端离线、请求超时、服务端异常、设备拔出、断电或强制结束进程导致的数据丢失、写入不完整或文件损坏，本工具不承担恢复或赔偿责任。
- 重要数据请保留独立备份，不要将本工具作为唯一存储位置。
- 后端目录**不要直接用资源管理器写入**。绕过虚拟盘写入的文件不会进入索引，可能造成同名冲突；如确需直接写入，写完后执行 `nascache rebuild` 重建索引。

## 路径校验规则

唯一要守的不变式：**虚拟盘的命名空间里不能出现工具自身占用的任何目录**，否则会递归（俄罗斯套娃）。

| 场景（程序位于 `D:\program\file`） | 结果 |
| --- | --- |
| 添加 `D:\program` | 拒绝（包含程序目录） |
| 添加 `D:\program\file` | 拒绝（与程序目录相同） |
| 添加 `D:\` | **拒绝**（包含程序目录） |
| 添加 `D:\Games` | 允许 |
| 添加 `E:\` | 允许（程序不在 E 盘） |

此外后端之间不能重复或嵌套，也不能与缓存目录、元数据目录、虚拟盘挂载点重合。

## 手工合并两个后端

聚合盘卸载后，两个后端是「同样的目录结构、不同的文件」，可以直接合并：

```powershell
# 先卸载虚拟盘，再用 robocopy 合并（/XO 跳过较旧文件，不会覆盖新内容）
robocopy "D:\PoolA" "D:\PoolB" /E /MOVE /XO
```

不要用资源管理器拖拽合并：遇到同名目录会逐个询问是否替换，很容易误覆盖。

## 项目结构

```
NasCache.sln
├─ src/
│  ├─ NasCache.Core/     缓存引擎 + 聚合核心（PoolOptions / PoolIndex / PoolRouter / Placement / PathValidator）
│  │  └─ Profiling/      访问画像（模型、存储、采集、进程名解析、块利用率与块大小建议）
│  ├─ NasCache.App/      聚合盘 Dokan 适配层（AggregateFileSystem）+ 命令行入口
│  └─ NasCache.Gui/      WinForms 控制面板（五页签、后端列表、逐项只读、应用设置）
├─ tests/
│  ├─ NasCache.Core.Tests/   缓存引擎、块缓存、索引、放置、路由、路径校验、访问画像测试
│  └─ NasCache.App.Tests/    聚合盘 Dokan 层行为测试（多后端命名空间、放置、删除、改名、画像采集接入）
└─ scripts/
   ├─ install-dokan.ps1   安装 Dokan 驱动（缺失时自动下载）
   └─ mount-selftest.ps1  挂载 + 读取正确性/缓存命中自测
```

## 环境要求

- Windows 10 / 11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Dokan 2.3.1.1000](https://github.com/dokan-dev/dokany/releases/tag/v2.3.1.1000)（挂载虚拟盘的前置驱动）
- 管理员权限（Dokan 挂载所需，GUI 的 manifest 已声明 `requireAdministrator`）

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

## 界面概览

主窗口分五个页签，顶部缓存状态区与底部按钮栏在任意页签下都可见：

| 页签 | 内容 |
| --- | --- |
| 存储布局 | 后端目录列表（增删、上下移动、逐项只读）、放置策略、每后端预留空间 |
| 缓存策略 | 缓存目录、SSD / RAM 容量、两级文件分档（进内存上限 / 整文件缓存上限）、后台预取 |
| 一致性 | 打开时版本校验、校验结果复用秒数、后端离线时是否继续用缓存 |
| 程序与日志 | 托盘与开机自启、日志级别与路径、CLI 配置导入导出 |
| 访问画像 | 采集开关、占用概览、导出/导入画像；整体 / 按文件夹 / 按进程切换查询；利用率与块大小建议；文件 Top 与热块列表；保存为文件夹 / 进程目标、按画像预热当前目标 / 已启用目标与停止；已保存目标勾选启用状态 |

改完设置后底部会显示「● 有未应用的更改」，点 **应用设置** 才写入配置：未挂载时只保存，已挂载时会询问是否立即重新挂载；缓存参数必须重新挂载才生效。后端列表的增删与排序是即时保存的。托盘与开机自启即时生效，不参与这套流程。

## 快速开始

1. 安装 Dokan：

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\install-dokan.ps1
   ```

2. 启动 GUI（会请求管理员权限）：运行 `dist\nascache-gui\nascache-ui.exe`。
3. 添加一个或多个后端目录：本地磁盘默认读写，网络共享 / 移动硬盘默认只读。
4. 选择本地缓存目录、SSD/RAM 容量和放置策略，点击「应用设置」保存，再点「挂载」。
5. 从 `X:` 打开文件即可，缓存状态、每后端可用空间与命中率会实时刷新。

> 提权后的进程看不到当前用户映射的网络盘符，GUI 会把选中的映射盘解析成 UNC；本地路径不受影响。

## 命令行用法

```text
nascache mount   [选项]           挂载虚拟盘（默认命令，常驻运行）
nascache status  [选项]           查看各后端最近一次的运行统计
nascache warm <虚拟路径> [选项]   预热：把指定目录整树读入缓存
nascache bench <虚拟文件> [选项]  对单个文件测试顺序/随机读取性能
nascache purge   [选项]           清空所有后端的 SSD 缓存
nascache prune   [--apply]        清理缓存根下已不属于当前后端的子目录（默认只列出）
nascache rebuild [选项]           从后端实际内容重建索引
nascache profile <子命令> [选项]  访问画像：list / folder / process / advise / export / import / warm / clear
nascache init    [选项]           生成默认池配置
```

常用示例：

```powershell
# 一个盘装两个后端：先填 E:\Games，满了再用 D:\Assets
nascache mount --mount=X: --backend=E:\Games --backend=D:\Assets --cache=C:\NasCache --ssd-gb=300

# 网络共享只读 + 本地盘读写
nascache mount --backend=\\NAS\Movies --backend=E:\Downloads --cache=C:\NasCache

# 按剩余空间均衡放置
nascache mount --backend=E:\A --backend=F:\B --placement=mostfree --cache=C:\NasCache

# 从后端重建索引（比如手工拷入过文件）
nascache rebuild --backend=E:\Games --backend=D:\Assets --metadata=C:\NasCache\pool

# 预热某个目录（自动跳过超过单文件上限的大文件）
nascache warm \SteamLibrary\steamapps\common\SomeGame --cache=C:\NasCache

# 清理已经不属于任何后端的缓存子目录（先列出，确认后加 --apply）
nascache prune --cache=C:\NasCache

# 测试单文件顺序/随机读性能
nascache bench \games\sample.bin --cache=C:\NasCache --iterations=3 --random-ops=2000

# 访问画像：概览、按文件夹、按进程、块大小建议
nascache profile list --cache=C:\NasCache
nascache profile folder \SteamLibrary\steamapps\common\SomeGame --cache=C:\NasCache
nascache profile process SomeGame.exe --cache=C:\NasCache
nascache profile advise --folder=\SteamLibrary\steamapps\common\SomeGame
nascache profile export --overall --out=all.ncp.jsonl
nascache profile export --folder=\SteamLibrary\steamapps\common\SomeGame --out=game.ncp.jsonl
nascache profile export --process=SomeGame.exe --out=SomeGame.ncp.jsonl
nascache profile import SomeGame.ncp.jsonl --dry-run
nascache profile import SomeGame.ncp.jsonl
nascache profile warm --folder=\SteamLibrary\steamapps\common\SomeGame --top 200
nascache profile warm --process=SomeGame.exe
nascache profile warm --targets
nascache profile clear --folder=\SteamLibrary\steamapps\common\SomeGame --yes
```

> `profile` 子命令的选项：`list` 看概览与占用；`folder <虚拟路径> [--top N]` / `process <exe名> [--top N]` 看单维度汇总、Top 文件与热块；`advise [--folder=<路径>|--process=<exe名>]` 只看块大小建议；`export --overall|--folder=<路径>|--process=<exe名> [--out=<文件>]` 导出 `.ncp.jsonl`（省略 `--out` 时写入当前目录 `nascache-profile-<维度>-<目标>-<时间>.ncp.jsonl`）；`import <文件> [--dry-run]` 先预览再导入，`--dry-run` 只统计不写；`warm --folder=<路径>|--process=<exe名>|--targets [--top N]` 按画像手动预热（`--targets` 预热已保存并勾选启用的文件夹/进程目标）；`clear --all|--folder=<路径>|--process=<exe名> --yes` 清理画像。
>
> 导出与导入规则：整体/文件夹导出写入 `machineId` 并只允许在同一台机器导入；进程导出不写 `machineId`、只保留目标进程的归属与块级记录，可在其他机器导入后按该进程预热。导入仅补充缺失，不覆盖已有统计与进程名。

常用参数：

| 参数 | 说明 |
| --- | --- |
| `--config=<路径>` | 缓存参数配置，默认当前目录 `nascache.json` |
| `--pool-config=<路径>` | 池配置，默认与缓存配置同目录的 `nascache.pool.json` |
| `--metadata=<路径>` | 索引/元数据目录，默认 `%ProgramData%\NasCache\pool` |
| `--mount=<X:>` | 虚拟盘符 |
| `--backend=<路径>` | 后端目录，**可重复指定**，顺序即填充顺序 |
| `--readonly` | 所有后端只读 |
| `--readonly-backend=<id>` | 指定后端只读，可重复（`b1`、`b2` 或路径） |
| `--placement=<策略>` | `sequential`（默认）/ `mostfree` |
| `--reserve-gb=<数字>` | 每后端预留空间，默认 `max(10GB, 1%)` |
| `--cache=<路径>` | SSD 缓存根目录，必须位于本地磁盘 |
| `--ssd-gb=<数字>` | SSD 缓存容量上限（**每个后端各自**的上限，N 个后端合计 N 倍），`0` 表示不限制 |
| `--ram-mb=<数字>` | RAM 缓存容量，`0` 表示关闭 |
| `--ram-max-mb=<数字>` | 允许进入 RAM 的单文件上限 |
| `--max-file-mb=<数字>` | 允许整文件缓存的单文件上限，`0` 表示不限制 |
| `--block-kb=<数字>` | 填充块 / 大文件块缓存大小，默认 1024 |
| `--ttl=<秒>` | 后端文件校验结果复用时间，默认 60 |
| `--exit-after=<秒>` | 运行指定秒数后自动卸载（测试用） |
| `--no-ram` / `--no-prefetch` / `--no-validate` / `--quiet` | 关闭对应能力 |

## 配置项

池配置保存在 `nascache.pool.json`（CLI）或 `%ProgramData%\NasCache\ui-pool.json`（GUI）：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `MountPoint` | `X:` | 虚拟盘符 |
| `Backends[]` | 空 | 后端列表，顺序即填充顺序 |
| `Backends[].ReadOnly` | 按类型 | 只读后端只提供读，不参与放置 |
| `Backends[].Kind` | 自动识别 | `Local` / `Usb` / `Network` |
| `Placement` | `Sequential` | `Sequential` / `MostFree` |
| `ReserveBytes` | `null` | 每后端预留空间，空则 `max(10GB, 1%)` |
| `ProbeIntervalMs` | `1000` | 后端心跳间隔 |
| `OfflineAfterMs` | `3000` | 连续失败多久判定离线 |
| `ProbeTimeoutMs` | `0`（自动） | 单次探测的耗时上限；0 表示取 `ProbeIntervalMs`（最少 1000ms） |
| `Exclusions` | `$RECYCLE.BIN` 等 | 列举后端时跳过的系统目录（不承担安全职责） |

缓存参数（`Cache` 字段）：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `CacheDirectory` | `D:\NasCache` | 本地 SSD 缓存根目录 |
| `SsdCacheSizeGb` | `5` | SSD 缓存上限，整文件与块缓存共用 |
| `RamCacheEnabled` | `true` | 是否启用 RAM 一级缓存 |
| `RamCacheSizeMb` | `1024` | RAM 缓存上限 |
| `RamMaxFileSizeMb` | `16` | 进内存的文件上限：不超过它才整份进 RAM |
| `RamChunkPromoteHits` | `3` | 大文件块在 SSD 命中多少次后提升进 RAM，`0` 表示不提升 |
| `MaxCacheFileSizeMb` | `64` | 整文件缓存上限：超过该大小不做整文件缓存，改走块缓存 |
| `PrefetchOnOpen` | `true` | 首次打开后是否后台整文件预取 |
| `BlockSizeKb` | `1024` | 填充块 / 块缓存大小 |
| `BackendReadConcurrency` | `4` | 单文件填充并发回源数 |
| `ValidateOnOpen` | `true` | 打开时校验后端文件是否变化 |
| `ValidateTtlSeconds` | `60` | 校验结果复用秒数 |
| `ServeStaleWhenBackendUnavailable` | `true` | 后端暂时不可达时继续用已有缓存 |
| `LogLevel` | `Info` | `Debug` / `Info` / `Warn` / `Error` |
| `StatsIntervalSeconds` | `10` | 统计刷新间隔 |

> 容量建议：**SSD 上限 ≥ 内存上限 × 5**（默认 1GB 内存 / 5GB SSD）。

访问画像配置（`Profile` 字段）：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `Enabled` | `true` | 是否采集访问画像；关闭后不采集也不落盘 |
| `MaxFiles` | `200000` | 全局文件记录上限 |
| `MaxBlocks` | `500000` | 全局块记录上限 |
| `MaxBlocksPerFile` | `65536` | 单文件块记录上限 |
| `MaxProcessesPerRecord` | `8` | 每条记录最多保留的进程归属数，超出并入 `other` |
| `MaxTotalSizeMb` | `512` | 画像文件总大小上限，超出按低热度 / 久未读取裁剪 |
| `RetentionDays` | `90` | 无访问自动清理天数，`0` 表示不清理 |
| `StatsWindowDays` | `7` | 利用率 / 建议的滚动统计窗口 |
| `ActivityHalfLifeDays` | `14` | 热度衰减半衰期（天） |
| `FlushIntervalSeconds` | `60` | 后台结算与增量落盘间隔（秒） |
| `AdviseUtilizationThreshold` | `0.30` | 低利用率阈值，低于它才给出调小建议 |
| `AdviseMinBlocks` / `AdviseMinBytesMb` | `100` / `64` | 样本门槛：块数或字节数达到其一才给建议 |
| `CandidateBlockSizesKb` | `64,128,256,512,1024` | 建议块大小档位（KB） |
| `Targets` | 空 | 已保存的文件夹 / 进程目标；`Enabled` 勾选状态决定是否纳入「预热已启用目标」（`BlockSizeKb` 为后续独立块大小预留，本版不生效） |

## 缓存目录结构

```
<cache>/
├─ <backendId>/                 # 每个后端一套缓存，共用根目录
│  ├─ objects/<xx>/<key>.blob   # 小文件整文件数据
│  ├─ objects/<xx>/<key>.json   # 小文件元数据
│  ├─ chunks/<xx>/<key>.json    # 大文件版本信息
│  ├─ chunks/<xx>/<key>/<n>.bin # 大文件块数据
│  ├─ logs/nascache.log         # 运行日志
│  └─ stats.json                # 统计快照
├─ profiles/v1/profile.jsonl    # 访问画像（全局一份，增量追加 + 定期压缩）
└─ ...
```

元数据目录（默认 `%ProgramData%\NasCache\pool`）：

```
index.jsonl     # 权威索引：相对路径 → 后端 + 目录树 +「后端 × 目录」已枚举标记
```

## 统计指标

| 指标 | 含义 |
| --- | --- |
| 命中率 `HitRate` | 本地（RAM + SSD 整文件 + SSD 块）服务字节数 / 总读取字节数 |
| 打开命中率 `OpenHitRate` | 打开文件时已有缓存的次数 / 总打开次数 |
| 后端回源流量 | 实际从后端读取的字节数（含预取与块填充），所有后端合计 |
| SSD 已用 | 整文件缓存 + 块缓存占用 |
| RAM 已用 | 内存档缓存占用 |
| 淘汰 | SSD 容量超限时被淘汰的条目数（整文件 + 块）与字节数 |
| 缓存写入失败 | 写入缓存盘失败（空间不足、权限不足等）的累计次数，大于 0 时界面状态行会标红提示 |

## 已知限制

- **单文件不能跨后端**：聚合是文件级的，一个文件必须完整落在某一个后端。放不进任何一个后端的单个大文件仍然放不下。
- **写满不迁移**：写入过程中后端写满会返回「磁盘已满」，不会自动搬到另一个后端（避免句柄与映射失效、数据残片）。可以手动把目录迁到别的后端后再写。
- **写入直通**：写入直接落后端并让对应缓存失效，没有写回缓存。
- **大文件只缓存热块**：顺序读取不进入块缓存；随机小读首次命中最多带来一个块（默认 1MB）的读放大。
- **缓存目录必须是本地磁盘**；本地 HDD 后端建议搭配 SSD 缓存目录。
- **版本校验**依赖文件长度与最后写入时间，后端文件被原地改写且时间戳未变时无法感知。
- **索引与后端不一致**：绕过虚拟盘直接写入后端后，需要 `nascache rebuild` 重建索引。已枚举过的目录不会自动重扫（不需要扫），因此外部写入不会自动出现。
- **从未访问过的目录在后端离线时仍然不可见**：目录可见性来自索引，没扫过又离线时无从得知。现在至少会打一条明确的 WARN（「在有后端离线时列不出内容」），不再静默返回空目录，直到后端恢复或跑一次 `nascache rebuild`。
- **索引规模**：`index.jsonl` 是 JSONL 全量快照，20 万文件时约 21 MB，回放约 0.9 秒（v0.3.2.1 起不再每次启动重写一遍快照）。再大建议改用分片或 SQLite。
- **探测无法取消**：`Directory.Exists` 不能中途取消，所以一个卡住的探测会占住探测线程（只占这一个，不叠加）。后端恢复后它返回，状态自动恢复；要彻底可控需要换 SMB 客户端库自己做连接超时。
- **访问画像只建议不改设置**：块大小建议只做提示，实际缓存仍使用全局 `BlockSizeKb`；已保存目标的独立 `BlockSizeKb` 只是预留位，要等 0.4.2+ 才生效。
- **访问画像不参与淘汰**：缓存淘汰仍是 v0.3.3 的统一 LRU（谁最久没读到谁先出），热度只用于展示、排序和后续版本。
- **画像导出为明文**：`.ncp.jsonl` 不含文件内容，但包含虚拟路径、进程名、读取次数/字节/时间与热度；整体/文件夹导出仅限本机导入（`machineId` 绑定），进程导出可分享。导入只补充缺失，不导入时不会删除本地记录；单文件上限 256MB。
- **按画像预热只做手动触发**：不自动在挂载后预热。版本校验以后端文件长度与最后写入秒为准；文件已更新时跳过（不预热旧块）。大文件只预热画像记录的热块，并映射到当前全局块大小；未记录的文件不预热。预热不写画像、不刷新热度、不改变淘汰顺序以外的任何统计。
- **画像只存本地**：仅记录池内相对路径、进程文件名、读取次数 / 字节 / 时间等统计和 4KB 页位图演化出的有效覆盖，不采集文件内容、完整进程路径，不联网；可在界面关闭采集或清空。

## 常见问题

**两个盘加起来够但单个盘不够，能装下一个大游戏吗？**
能，前提是游戏里**每一个单独文件**都放得进某一个后端的可用空间。游戏通常由大量文件组成，放置是逐个文件选后端的：默认「顺序」策略先把第一块盘填到预留线（默认 10GB 或 1%，取大）以下，再用下一块；「剩余空间最多」策略则按剩余空间把文件分摊到各盘。所以整个游戏目录可以横跨两块盘。
真正装不下的是**单个文件**本身超过任一后端可用空间——文件级聚合不会把一个文件拆到两个后端。另外，写入过程中某块盘中途写满不会自动搬到另一块（见「已知限制」）。

**卸载后数据会不会乱？**
不会。后端就是普通文件夹：目录结构两边一致，文件不重复。用 `robocopy /E /MOVE /XO` 合并即可，也可以直接单独使用某一个后端。

**为什么网络盘是只读的？**
默认安全姿态。只读同样能拿到完整的读取加速；确实需要写入时，在 GUI 里切换并确认风险即可。

**命中率很低？**
首次运行全是冷数据，命中率会随重复访问逐步上升；SSD 上限过小会导致热数据反复被淘汰。

**后端离线会怎样？**
读取：开了 `ServeStaleWhenBackendUnavailable` 就继续用已有缓存，否则报错。写入：直接失败并提示检查设备，不会静默成功。状态条会显示离线后端数量，日志里也有对应记录。

**挂载时会不会等很久？**
不会。挂载不再扫描后端，只回放已有索引；缺的部分在后台补齐（状态条显示「索引补齐中 N 个目录」），浏览目录时按需枚举，不等后台跑完。实测 5100 个目录的 SMB 后端：挂载 143 ms，后台补齐 3.8 秒；索引已建立时再次挂载 129 ms。

## 版本历史

| 版本 | 主要变化 |
| --- | --- |
| v0.4.1 | 画像导出/导入与按画像预热：三维度导出 `.ncp.jsonl`（整体/文件夹带 `machineId` 仅限本机，进程导出可分享且必带块级记录，单文件 ≤256MB）；导入仅补充缺失、不覆盖已有统计/不改归属进程名、文件已更新只补归属不补块、超 90 天热度清零、坏行跳过与上限裁剪；GUI 第五页签与 CLI 新增导出/导入/按画像预热（文件夹/进程/已启用目标，`--top`，大文件只预热热块并按字节区间映射当前块大小，整文件缓存档整份预热，预热不计入画像）；已保存目标改为勾选启用状态；导出快照中的热度包含未结算增量 |
| v0.4.0 | 访问画像：所有真实读取统一记录（文件级 + 块级 + 进程归属小表）；整体 / 文件夹 / 进程三维查看；4KB 页位图统计热块有效覆盖与利用率；按维度给出块大小建议（只建议不自动改）；画像存为 `<缓存根>\profiles\v1\profile.jsonl`（增量追加 + 60 秒后台落盘，20 万文件 / 50 万块 / 512MB 上限，90 天清理）；GUI 新增第五页签「访问画像」，CLI 新增 `nascache profile`；不改淘汰逻辑 |
| v0.3.3 | 缓存淘汰规则统一：整文件与块合并到同一条 LRU 队列，按最近一次**读到数据**的时间比较，去掉「块必须给整文件让位」的两段式配额；淘汰量按「超出多少腾多少」；淘汰移到后台线程、改用队列尾部取最旧项（不再扫描全表）；整文件重复读取会刷新最近访问时间；清理过期元数据缓存；缓存盘写入失败在状态行标红提示；淘汰计数改为按条目数统计 |
| v0.3.2.2 | 修复后端探测在网络不可达时会长时间阻塞的问题：探测改为单线程串行、每个后端同时只有一个在飞、带超时窗口，NAS 断电从「几分钟判不出来」变为约 3 秒判定离线；补齐 1231/1232/121/12002/19/21 等错误码映射为「设备未就绪 / 拒绝访问」；容量读数未知时不再拒绝写入 |
| v0.3.2.1 | 遗留问题清理版，无新功能：缓存上限的统计口径改为「每后端 × 后端数」（原先多后端会显示成 15GB / 5GB）；新增 `nascache prune` 清理改路径后遗留的无主缓存目录；索引回放跳过重复压缩，20 万文件从约 1.6 秒降到约 0.95 秒；后端离线改为窗口顶部横幅提示；离线且未枚举过的目录不再静默返回空；越界提示可勾选「不再重复提醒」 |
| v0.3.2 | 修复索引不随后端配置对账导致的两个严重问题：改了后端路径或移除后端后，旧路径的文件仍显示在虚拟盘上；后端 Id 改为由路径派生，不再复用编号 |
| v0.3.1 | （内部构建，未单独发布，内容已包含在 v0.3.2 中）挂载不再扫描后端（后台补齐 + 按需枚举）；修正无权限目录会导致整次重建失败；单遍枚举让 SMB 补齐快一倍以上；索引按「后端 × 目录」记账，可续扫、不误判离线后端 |
| v0.3.0 | ⚠️ 已废弃，请用 v0.3.2。多路径聚合存储：多个后端目录合成一个盘符、两种放置策略、索引即权威、逐后端只读、离线 failover；GUI 改为四页签并新增「应用设置」 |
| v0.2.2 | 访问模式改回单选按钮；后端支持本地 HDD；修复大文件在后端变化后 RAM 热块残留旧数据 |
| v0.2.1 | GUI 高级设置、全量配置项、读写模式滑块 |
| v0.2.0 | 大文件热块提升 RAM 缓存与全局 LRU |
| v0.1.0 | 首个版本：SMB 网络共享透明缓存盘 |

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 开源。
