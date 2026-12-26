using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DokanNet;
using Microsoft.Win32;
using NasCache.App;
using NasCache.Core;
using Timer = System.Windows.Forms.Timer;

namespace NasCache.Gui;

public sealed class MainForm : Form
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NasCache");

    private static readonly string ConfigPath = Path.Combine(DataDirectory, "ui-config.json");
    private static readonly string PoolConfigPath = Path.Combine(DataDirectory, "ui-pool.json");
    private const string AutoStartTaskName = "NasCacheAccel";

    // ---- 存储布局 ----
    private readonly ComboBox _cboMount = new();
    private readonly ComboBox _cboPlacement = new();
    private readonly NumericUpDown _numReserveGb = new();
    private readonly ListView _lstBackends = new();
    private readonly TextBox _txtBackendInput = new();

    // ---- 缓存策略 ----
    private readonly TextBox _txtCacheDir = new();
    private readonly RadioButton _rdoSsdOnly = new();
    private readonly RadioButton _rdoRamSsd = new();
    private readonly NumericUpDown _numSsdGb = new();
    private readonly NumericUpDown _numRamMb = new();
    private readonly NumericUpDown _numMaxFileMb = new();
    private readonly NumericUpDown _numRamMaxMb = new();
    private readonly NumericUpDown _numBlockKb = new();
    private readonly NumericUpDown _numPromoteHits = new();
    private readonly NumericUpDown _numBackendConcurrency = new();
    private readonly CheckBox _chkPrefetch = new();
    private readonly Label _lblRatioHint = new();
    private readonly Label _lblTierHint = new();
    private readonly Panel _tierPanel = new();

    // ---- 访问画像 ----
    private readonly CheckBox _chkProfileEnabled = new();
    private readonly Label _lblProfileInfo = new();
    private readonly ProfileOverviewPanel _profileOverview = new();
    private readonly ToolTip _profileOverviewTip = new();
    private readonly ComboBox _cboProfileDim = new();
    private readonly ComboBox _cboProfileTarget = new();
    private readonly ListView _lstProfileFiles = new();
    private readonly ListView _lstProfileBlocks = new();
    private readonly Label _lblProfileBlocks = new();
    private readonly CheckedListBox _lstProfileTargets = new();
    private readonly Button _btnProfileSaveFolder = new();
    private readonly Button _btnProfileSaveProcess = new();
    private readonly Button _btnProfileExport = new();
    private readonly Button _btnProfileImport = new();
    private readonly Button _btnProfileWarmCurrent = new();
    private readonly Button _btnProfileWarmTargets = new();
    private readonly Button _btnProfileWarmSwitch = new();
    private readonly Button _btnProfileWarmStop = new();
    private readonly Label _lblProfileWarmStatus = new();
    private readonly ProgressBar _profileWarmBar = new();
    private CancellationTokenSource? _profileWarmCts;
    private bool _profileWarming;
    private bool _cacheSwitchBusy;
    private readonly Button _btnPurgeCache = new();
    private bool _profileImporting;
    private bool _loadingProfileTargets;
    private TabPage? _profilePage;
    private TabControl? _tabs;
    private int _profileTick;
    private bool _profileRefreshing;
    private string? _profileSelectedPath;
    private ProfileDimension _lastProfileDim;
    private double _profileHeatMax;

    // ---- 一致性 ----
    private readonly CheckBox _chkValidateOnOpen = new();
    private readonly NumericUpDown _numValidateTtl = new();
    private readonly CheckBox _chkServeStale = new();

    // ---- 程序与日志 ----
    private readonly CheckBox _chkMinimizeTray = new();
    private readonly CheckBox _chkAutoStart = new();
    private readonly CheckBox _chkSuppressHints = new();
    private readonly ComboBox _cboLogLevel = new();
    private readonly TextBox _txtLogFile = new();
    private readonly NumericUpDown _numStatsInterval = new();

    // ---- 常驻状态区 ----
    private readonly Label _lblStatus = new();
    private readonly Label _lblHit = new();
    private readonly Label _lblRead = new();
    private readonly Label _lblNet = new();
    private readonly Label _lblEvict = new();
    private readonly Label _lblSsd = new();
    private readonly Label _lblRam = new();
    private readonly Label _lblFiles = new();
    private readonly Label _lblOpenHit = new();
    private readonly Label _lblOfflineBanner = new();
    private readonly ProgressBar _barSsd = new();
    private readonly Panel _chart = new();
    private readonly List<double> _hitHistory = new();
    private readonly TextBox _txtLog = new();

    private readonly Button _btnMount = new();
    private readonly Button _btnApply = new();
    private readonly Label _lblDirty = new();
    private readonly Button _btnUnmount = new();
    private readonly Button _btnRemoveBackend = new();
    private readonly Button _btnToggleReadOnly = new();
    private readonly Button _btnLogToggle = new();
    private readonly Timer _timer = new();

    private TableLayoutPanel? _rootLayout;
    private GroupBox? _logGroup;
    private bool _logVisible;
    private NotifyIcon? _tray;

    private PoolRouter? _router;
    private Log? _log;
    private Dokan? _dokan;
    private DokanInstance? _instance;
    private AggregateFileSystem? _fileSystem;
    private PoolOptions? _activePool;
    private PoolOptions _pool = new();
    private CacheOptions _options = new();
    private CancellationTokenSource? _fillCts;
    private string? _fillStatus;
    private UiPrefs _prefs = new();
    private readonly bool _autoStart;
    private bool _exitRequested;
    private bool _loading;
    private bool _closing;

    /// <summary>已保存/已应用的配置快照，用来判断界面上是否有未应用的改动。</summary>
    private string? _appliedSnapshot;
    private bool _snapshotReady;
    private bool _hasPendingChanges;
    private string _titleBase = "NasCache - 多路径聚合缓存加速";
    private Font? _fontBold;

    // DPI 自适应：按 96 DPI 逻辑列宽保存各 ListView 初始列宽，句柄创建 / DPI 变化 / 缩放时按比例还原
    private readonly Dictionary<ListView, int[]> _dpiListColumns = new();
    private readonly Dictionary<ListView, int> _dpiStretchColumns = new();

    public MainForm(bool autoStart = false)
    {
        _autoStart = autoStart;
        _prefs = UiPrefs.Load();
        BuildUi();
        LoadSettings();
        MarkApplied();
        UpdateStatus();
        UpdateButtons();
        SetupTray();
        Shown += OnShown;

        _timer.Interval = 1000;
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    // ================= UI 骨架 =================

    private void BuildUi()
    {
        Text = "NasCache - 多路径聚合缓存加速";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9F);
        ClientSize = new Size(920, 990);
        MinimumSize = new Size(880, 720);
        _titleBase = Text;
        _fontBold = new Font(Font, FontStyle.Bold);

        _rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10, 8, 10, 4),
            Margin = Padding.Empty,
        };
        _rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0F));

        _logGroup = BuildLogGroup();
        _logGroup.Visible = false;

        _rootLayout.Controls.Add(BuildStatusGroup(), 0, 0);
        _rootLayout.Controls.Add(BuildTabs(), 0, 1);
        _rootLayout.Controls.Add(_logGroup, 0, 2);

        Controls.Add(_rootLayout);
        Controls.Add(BuildButtonBar());

        HookDirtyTracking(_rootLayout);

        FormClosing += OnFormClosing;
        Load += (_, _) =>
        {
            ClampWindowToWorkingArea();
            _chart.MinimumSize = new Size(0, ScaleLogical(96));
            _barSsd.MinimumSize = new Size(0, ScaleLogical(14));
        };
        DpiChanged += (_, _) =>
        {
            if (IsDisposed) return;
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                ClampWindowToWorkingArea();
                UpdateLogRowHeight();
                _chart.MinimumSize = new Size(0, ScaleLogical(96));
                _barSsd.MinimumSize = new Size(0, ScaleLogical(14));
                if (_tierPanel.IsHandleCreated) ApplyTierPanelMinHeight();
            });
        };
        SystemEvents.SessionEnding += (_, _) => _exitRequested = true;
    }

    private float CurrentDpiFactor => DeviceDpi > 0 ? DeviceDpi / 96f : 1f;

    private int ScaleLogical(int px) => Math.Max(1, (int)Math.Round(px * CurrentDpiFactor));

    /// <summary>按当前工作区限制最小窗口尺寸与初始窗口高度，避免 2K/4K 缩放后窗口超出屏幕高度。</summary>
    private void ClampWindowToWorkingArea()
    {
        if (WindowState != FormWindowState.Normal) return;
        var wa = Screen.FromControl(this).WorkingArea;
        var minW = Math.Min(ScaleLogical(880), wa.Width);
        var minH = Math.Min(ScaleLogical(700), Math.Max(320, wa.Height - ScaleLogical(24)));
        MinimumSize = new Size(minW, minH);

        var maxW = Math.Max(minW, (int)Math.Round(wa.Width * 0.96));
        var maxH = Math.Max(minH, wa.Height - ScaleLogical(16));
        if (Height > maxH || Width > maxW)
        {
            var w = Math.Min(Width, maxW);
            var h = Math.Min(Height, maxH);
            Size = new Size(Math.Max(minW, w), Math.Max(minH, h));
        }

        if (Handle != IntPtr.Zero)
        {
            var x = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - Width));
            var y = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
            if (x != Left || y != Top) Location = new Point(x, y);
        }
    }

    private void UpdateLogRowHeight()
    {
        if (_rootLayout == null) return;
        _rootLayout.RowStyles[2] = new RowStyle(SizeType.Absolute, _logVisible ? ScaleLogical(154) : 0F);
    }

    private void SetupDpiColumns(ListView lv, int[] baseWidths, int stretchColumnIndex)
    {
        _dpiListColumns[lv] = baseWidths;
        if (stretchColumnIndex >= 0) _dpiStretchColumns[lv] = stretchColumnIndex;
        ApplyDpiColumns(lv);
        lv.HandleCreated += (_, _) => ApplyDpiColumns(lv);
        lv.DpiChangedAfterParent += (_, _) => ApplyDpiColumns(lv);
        lv.Resize += (_, _) => ScheduleStretchColumn(lv);
    }

    private static int GetListDpi(ListView lv) =>
        lv.IsHandleCreated && lv.DeviceDpi > 0 ? lv.DeviceDpi : 96;

    private void ApplyDpiColumns(ListView lv) => ApplyDpiColumns(lv, GetListDpi(lv));

    private void ApplyDpiColumns(ListView lv, int dpi)
    {
        if (lv.IsDisposed || !_dpiListColumns.TryGetValue(lv, out var baseWidths) || lv.Columns.Count < baseWidths.Length) return;
        var s = dpi / 96f;
        for (var i = 0; i < baseWidths.Length; i++)
            lv.Columns[i].Width = Math.Max(24, (int)Math.Round(baseWidths[i] * s));
        ApplyDpiStretchColumn(lv, dpi);
    }

    private void ScheduleStretchColumn(ListView lv)
    {
        if (lv.IsDisposed || !lv.IsHandleCreated || lv.Disposing) return;
        BeginInvoke(() =>
        {
            if (!lv.IsDisposed && !lv.Disposing) ApplyDpiStretchColumn(lv);
        });
    }

    private void ApplyDpiStretchColumn(ListView lv, int? dpiOverride = null)
    {
        if (lv.IsDisposed || !_dpiStretchColumns.TryGetValue(lv, out var stretchIdx) || stretchIdx >= lv.Columns.Count) return;
        if (!_dpiListColumns.TryGetValue(lv, out var baseWidths) || stretchIdx >= baseWidths.Length) return;
        var dpi = dpiOverride ?? (lv.IsHandleCreated && lv.DeviceDpi > 0 ? lv.DeviceDpi : (DeviceDpi > 0 ? DeviceDpi : 96));
        var baseMin = Math.Max(40, (int)Math.Round(baseWidths[stretchIdx] * dpi / 96f));
        // 拉伸列最小宽度允许收缩到合适下限，优先保证其余列完整显示、不出现横向滚动条
        var minStretch = Math.Min(baseMin, Math.Max(80, (int)Math.Round(130 * dpi / 96f)));
        var otherSum = 0;
        for (var i = 0; i < lv.Columns.Count; i++)
            if (i != stretchIdx) otherSum += lv.Columns[i].Width;
        var target = Math.Max(minStretch, lv.ClientSize.Width - otherSum - Math.Max(8, (int)Math.Round(8 * dpi / 96f)));
        if (lv.Columns[stretchIdx].Width != target) lv.Columns[stretchIdx].Width = target;
    }

    /// <summary>顶部常驻区：状态 + 指标 + SSD 占用条 + 命中率曲线。任何 Tab 下都可见。</summary>
    private GroupBox BuildStatusGroup()
    {
        var group = new GroupBox
        {
            Text = "缓存状态",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            // Padding.Top 必须大于标题字高：GroupBox 自算首选高度用 Padding.Top，实际子控件 Top 却排在标题下方
            Padding = new Padding(12, Math.Max(22, Font.Height + 4), 12, 8),
            Margin = new Padding(0, 0, 0, 6),
        };

        _lblStatus.Text = "状态：未挂载";
        _lblStatus.Font = new Font(Font, FontStyle.Bold);
        _lblStatus.AutoSize = true;
        _lblStatus.Margin = new Padding(0, 2, 0, 2);

        // 离线是「有数据但读不到」的状态，不能只写在状态行末尾。
        // 用一条独立横幅，任一行后端掉线就出现，恢复后自动收起（不占高度）。
        _lblOfflineBanner.AutoSize = true;
        _lblOfflineBanner.Dock = DockStyle.Fill;
        _lblOfflineBanner.TextAlign = ContentAlignment.MiddleLeft;
        _lblOfflineBanner.BackColor = Color.FromArgb(255, 244, 229);
        _lblOfflineBanner.ForeColor = Color.FromArgb(138, 75, 0);
        _lblOfflineBanner.Font = new Font(Font, FontStyle.Bold);
        _lblOfflineBanner.Padding = new Padding(8, 5, 8, 5);
        _lblOfflineBanner.Margin = new Padding(0, 2, 0, 6);
        _lblOfflineBanner.Visible = false;

        var metrics = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = Padding.Empty,
            Dock = DockStyle.Fill,
        };

        foreach (var label in new[]
                 {
                     _lblHit, _lblRead, _lblNet, _lblEvict,
                     _lblSsd, _lblRam, _lblFiles, _lblOpenHit,
                 })
        {
            label.AutoSize = true;
            label.Margin = new Padding(0, 2, 20, 2);
            metrics.Controls.Add(label);
        }

        _barSsd.AutoSize = false;
        _barSsd.MinimumSize = new Size(0, ScaleLogical(14));
        _barSsd.Dock = DockStyle.Fill;
        _barSsd.Margin = new Padding(0, 6, 0, 6);

        _chart.Dock = DockStyle.Fill;
        _chart.Margin = Padding.Empty;
        _chart.MinimumSize = new Size(0, ScaleLogical(96));
        _chart.BackColor = Color.White;
        _chart.BorderStyle = BorderStyle.FixedSingle;
        _chart.Paint += DrawHitChart;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 5,
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(_lblOfflineBanner, 0, 0);
        layout.Controls.Add(_lblStatus, 0, 1);
        layout.Controls.Add(metrics, 0, 2);
        layout.Controls.Add(_barSsd, 0, 3);
        layout.Controls.Add(_chart, 0, 4);

        group.Controls.Add(layout);
        return group;
    }

    private TabControl BuildTabs()
    {
        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Padding = new Point(14, 5),
            Margin = Padding.Empty,
        };
        tabs.TabPages.Add(BuildStoragePage());
        tabs.TabPages.Add(BuildCachePage());
        tabs.TabPages.Add(BuildConsistencyPage());
        tabs.TabPages.Add(BuildProgramPage());
        tabs.TabPages.Add(BuildProfilePage());
        _tabs = tabs;
        return tabs;
    }

    // ================= Tab 五：访问画像 =================

    private TabPage BuildProfilePage()
    {
        var page = new TabPage("访问画像") { Padding = new Padding(0), AutoScroll = true };
        _profilePage = page;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 8,
            Padding = new Padding(10, 3, 10, 3),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 168F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 126F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 104F));

        // 第 0 行：开关、状态、刷新、清空
        var topBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        _chkProfileEnabled.Text = "启用访问画像记录（重新挂载后生效）";
        _chkProfileEnabled.AutoSize = true;
        _chkProfileEnabled.Margin = new Padding(0, 5, 16, 0);
        topBar.Controls.Add(_chkProfileEnabled);

        _lblProfileInfo.AutoSize = true;
        _lblProfileInfo.Margin = new Padding(0, 5, 16, 0);
        _lblProfileInfo.Text = "画像：未加载";
        topBar.Controls.Add(_lblProfileInfo);

        var btnRefresh = new Button { Text = "刷新", Size = new Size(76, 27), Margin = new Padding(0, 0, 6, 0) };
        btnRefresh.Click += (_, _) => RefreshProfileAll();
        topBar.Controls.Add(btnRefresh);

        var btnClear = new Button { Text = "清空全部画像", Size = new Size(110, 27), Margin = new Padding(0, 0, 6, 0) };
        btnClear.Click += (_, _) => ClearAllProfileFromUi();
        topBar.Controls.Add(btnClear);
        root.Controls.Add(topBar, 0, 0);

        // 第 1 行：维度与目标
        var queryBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        queryBar.Controls.Add(new Label { Text = "查看维度：", AutoSize = true, Margin = new Padding(0, 6, 2, 0) });
        _cboProfileDim.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboProfileDim.Width = 100;
        _cboProfileDim.Items.AddRange(new object[] { "整体", "按文件夹", "按进程" });
        _cboProfileDim.SelectedIndex = 0;
        _cboProfileDim.SelectedIndexChanged += (_, _) => UpdateProfileTargetChoices();
        _cboProfileDim.Margin = new Padding(0, 2, 10, 0);
        queryBar.Controls.Add(_cboProfileDim);

        queryBar.Controls.Add(new Label { Text = "目标：", AutoSize = true, Margin = new Padding(0, 6, 2, 0) });
        _cboProfileTarget.DropDownStyle = ComboBoxStyle.DropDown;
        _cboProfileTarget.Width = 280;
        _cboProfileTarget.Enabled = false;
        _cboProfileTarget.Margin = new Padding(0, 2, 10, 0);
        queryBar.Controls.Add(_cboProfileTarget);

        var btnQuery = new Button { Text = "查询", Size = new Size(64, 27), Margin = new Padding(0, 0, 6, 0) };
        btnQuery.Click += (_, _) => RunProfileQuery(silent: false);
        queryBar.Controls.Add(btnQuery);

        _btnProfileSaveFolder.Text = "保存为文件夹目标";
        _btnProfileSaveFolder.Size = new Size(118, 27);
        _btnProfileSaveFolder.Margin = new Padding(0, 0, 6, 0);
        _btnProfileSaveFolder.Click += (_, _) => SaveCurrentProfileTarget(folder: true);
        queryBar.Controls.Add(_btnProfileSaveFolder);

        _btnProfileSaveProcess.Text = "保存为进程目标";
        _btnProfileSaveProcess.Size = new Size(106, 27);
        _btnProfileSaveProcess.Margin = new Padding(0, 0, 0, 0);
        _btnProfileSaveProcess.Click += (_, _) => SaveCurrentProfileTarget(folder: false);
        queryBar.Controls.Add(_btnProfileSaveProcess);
        root.Controls.Add(queryBar, 0, 1);

        // 第 2 行：画像导出/导入（规则提示）
        var fileBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 4),
        };
        _btnProfileExport.Text = "导出画像…";
        _btnProfileExport.Size = new Size(92, 27);
        _btnProfileExport.Margin = new Padding(0, 0, 6, 0);
        _btnProfileExport.Click += (_, _) => ExportProfileFromUi();
        fileBar.Controls.Add(_btnProfileExport);

        _btnProfileImport.Text = "导入画像…";
        _btnProfileImport.Size = new Size(92, 27);
        _btnProfileImport.Margin = new Padding(0, 0, 6, 0);
        _btnProfileImport.Click += (_, _) => ImportProfileFromUi();
        fileBar.Controls.Add(_btnProfileImport);

        fileBar.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(6, 6, 0, 0),
            Text = "整体/文件夹导出仅限本机使用；进程导出可分享给其他 NasCache 用户。",
        });
        root.Controls.Add(fileBar, 0, 2);

        // 第 3 行：按画像预热（手动触发，只做文件夹/进程/已启用目标）
        var warmBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 0),
        };
        _btnProfileWarmSwitch.Text = "一键预热加速";
        _btnProfileWarmSwitch.Size = new Size(116, 27);
        _btnProfileWarmSwitch.Margin = new Padding(0, 0, 8, 0);
        _btnProfileWarmSwitch.BackColor = Color.FromArgb(31, 111, 181);
        _btnProfileWarmSwitch.ForeColor = Color.White;
        _btnProfileWarmSwitch.FlatStyle = FlatStyle.Flat;
        _btnProfileWarmSwitch.Click += (_, _) => StartSwitchWarm();
        _btnProfileWarmSwitch.EnabledChanged += (_, _) =>
        {
            _btnProfileWarmSwitch.BackColor = _btnProfileWarmSwitch.Enabled ? Color.FromArgb(31, 111, 181) : SystemColors.Control;
            _btnProfileWarmSwitch.ForeColor = _btnProfileWarmSwitch.Enabled ? Color.White : SystemColors.GrayText;
        };
        warmBar.Controls.Add(_btnProfileWarmSwitch);

        _btnProfileWarmCurrent.Text = "按画像预热当前目标";
        _btnProfileWarmCurrent.Size = new Size(150, 27);
        _btnProfileWarmCurrent.Margin = new Padding(0, 0, 6, 0);
        _btnProfileWarmCurrent.Click += (_, _) => StartProfileWarm(targets: false);
        warmBar.Controls.Add(_btnProfileWarmCurrent);

        _btnProfileWarmTargets.Text = "预热已启用目标";
        _btnProfileWarmTargets.Size = new Size(126, 27);
        _btnProfileWarmTargets.Margin = new Padding(0, 0, 6, 0);
        _btnProfileWarmTargets.Click += (_, _) => StartProfileWarm(targets: true);
        warmBar.Controls.Add(_btnProfileWarmTargets);

        _btnProfileWarmStop.Text = "停止预热";
        _btnProfileWarmStop.Size = new Size(88, 27);
        _btnProfileWarmStop.Margin = new Padding(0, 0, 6, 0);
        _btnProfileWarmStop.Visible = false;
        _btnProfileWarmStop.Click += (_, _) => _profileWarmCts?.Cancel();
        warmBar.Controls.Add(_btnProfileWarmStop);

        var warmPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            Margin = new Padding(0, 0, 0, 4),
        };
        warmPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        warmPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        warmPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        warmPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        warmPanel.Controls.Add(warmBar, 0, 0);

        _profileWarmBar.Dock = DockStyle.Fill;
        _profileWarmBar.MinimumSize = new Size(0, 10);
        _profileWarmBar.Margin = new Padding(0, 2, 0, 2);
        warmPanel.Controls.Add(_profileWarmBar, 0, 1);

        _lblProfileWarmStatus.AutoSize = true;
        _lblProfileWarmStatus.Dock = DockStyle.Fill;
        _lblProfileWarmStatus.Margin = new Padding(0, 1, 0, 1);
        _lblProfileWarmStatus.Margin = new Padding(0);
        _lblProfileWarmStatus.Text = "一键预热加速：卸载虚拟盘后切换缓存、再自动重挂原盘符；普通预热只做增量补充。";
        warmPanel.Controls.Add(_lblProfileWarmStatus, 0, 2);

        _profileOverviewTip.SetToolTip(_btnProfileWarmSwitch,
            "把缓存切换为当前目标（按文件夹/按进程，非整体维度）的画像热数据：\r\n" +
            "1. 点击后弹出一次确认框；确认后先卸载虚拟盘，预热完成后自动重新挂载回原盘符。\r\n" +
            "2. 卸载期间若有程序仍在读写虚拟盘，可能出现读取错误或崩溃；请务必先退出相关游戏和软件。\r\n" +
            "3. 卸载后无外部读写干扰：保留目标已有缓存、清理无关旧缓存，再按热度补入缺失数据（带进度条，可停止预热）。\r\n" +
            "4. 读取不计入画像。普通“按画像预热当前目标/已启用目标”仍是挂载状态下增量补充、不动虚拟盘。");
        root.Controls.Add(warmPanel, 0, 3);

        // 第 4 行：可视化概览（KPI 卡片 + 块利用率/分布 + 请求直方图 + 块大小建议）
        _profileOverview.Dock = DockStyle.Fill;
        _profileOverview.Margin = new Padding(0, 2, 0, 6);
        _profileOverview.ShowPlaceholder("挂载并产生真实读取后，这里显示读取参数、块缓存利用率与块大小建议。");
        _profileOverviewTip.AutoPopDelay = 30000;
        _profileOverviewTip.InitialDelay = 350;
        _profileOverviewTip.ReshowDelay = 100;
        _profileOverviewTip.ShowAlways = true;
        _profileOverviewTip.SetToolTip(_profileOverview,
            "块利用率：有效覆盖字节 ÷ 样本块总字节（按块字节加权）；只统计有块记录的大文件，整文件缓存的小文件不参与。\r\n" +
            "利用率分布：样本块按利用率分档的块数占比（<25% / 25~50% / 50~80% / ≥80%）。\r\n" +
            "读取请求分布：读取大小 6 档直方图；常见请求为累计次数过半所在档的上界，平均请求为各档代表值加权。\r\n" +
            "读取模式：顺序读取次数与随机读取次数的比例。\r\n" +
            "块大小建议：只给建议，不自动修改。");
        root.Controls.Add(_profileOverview, 0, 4);

        // 第 5 行：文件 Top
        _lstProfileFiles.Dock = DockStyle.Fill;
        _lstProfileFiles.View = View.Details;
        _lstProfileFiles.FullRowSelect = true;
        _lstProfileFiles.GridLines = false;
        _lstProfileFiles.HideSelection = false;
        _lstProfileFiles.MultiSelect = false;
        _lstProfileFiles.ShowItemToolTips = true;
        _lstProfileFiles.Columns.Add("热度", 78, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("路径", 250);
        _lstProfileFiles.Columns.Add("打开", 56, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("读取次数", 76, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("读取量", 80, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("平均利用率", 92, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("块数", 56, HorizontalAlignment.Right);
        _lstProfileFiles.Columns.Add("最后读取", 130);
        _lstProfileFiles.OwnerDraw = true;
        _lstProfileFiles.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        _lstProfileFiles.DrawItem += OnProfileFileDrawItem;
        _lstProfileFiles.DrawSubItem += OnProfileFileDrawSubItem;
        _lstProfileFiles.SelectedIndexChanged += (_, _) => LoadSelectedProfileBlocks();
        root.Controls.Add(_lstProfileFiles, 0, 5);
        SetupDpiColumns(_lstProfileFiles, new[] { 78, 250, 56, 76, 80, 92, 56, 130 }, stretchColumnIndex: 1);

        // 第 6 行：热块
        var blockPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 4, 0, 0),
        };
        blockPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        blockPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        blockPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _lblProfileBlocks.AutoSize = true;
        _lblProfileBlocks.Text = "热块列表：在上方选择一个文件后显示最热的前 200 个块。";
        blockPanel.Controls.Add(_lblProfileBlocks, 0, 0);

        _lstProfileBlocks.Dock = DockStyle.Fill;
        _lstProfileBlocks.View = View.Details;
        _lstProfileBlocks.FullRowSelect = true;
        _lstProfileBlocks.GridLines = true;
        _lstProfileBlocks.HideSelection = false;
        _lstProfileBlocks.Columns.Add("块号", 60, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("偏移", 100, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("块大小", 80, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("热度", 66, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("读取次数", 72, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("利用率", 66, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("有效覆盖", 84, HorizontalAlignment.Right);
        _lstProfileBlocks.Columns.Add("最后读取", 140);
        blockPanel.Controls.Add(_lstProfileBlocks, 0, 1);
        root.Controls.Add(blockPanel, 0, 6);
        SetupDpiColumns(_lstProfileBlocks, new[] { 60, 100, 80, 66, 72, 66, 84, 140 }, stretchColumnIndex: -1);

        // 第 7 行：已保存的目标（勾选=纳入“预热已启用目标”；独立块大小为预留位）
        var targetPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 4, 0, 0),
        };
        targetPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        targetPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        targetPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        targetPanel.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "已保存的画像目标（勾选 = 纳入“预热已启用目标”；独立块大小后续版本生效）：",
        }, 0, 0);
        _lstProfileTargets.Dock = DockStyle.Fill;
        _lstProfileTargets.IntegralHeight = false;
        _lstProfileTargets.CheckOnClick = true;
        _lstProfileTargets.ItemCheck += OnProfileTargetItemCheck;
        targetPanel.Controls.Add(_lstProfileTargets, 0, 1);
        root.Controls.Add(targetPanel, 0, 7);

        page.Controls.Add(root);
        page.Resize += (_, _) => AdjustProfileRowHeights();
        page.VisibleChanged += (_, _) => { if (page.Visible) AdjustProfileRowHeights(); };
        page.HandleCreated += (_, _) => AdjustProfileRowHeights();
        page.HandleCreated += (_, _) => UpdateWarmStatusWrapWidth(root, warmPanel);
        page.Resize += (_, _) => UpdateWarmStatusWrapWidth(root, warmPanel);
        return page;
    }

    private void UpdateWarmStatusWrapWidth(TableLayoutPanel root, Control warmPanel)
    {
        var maxW = Math.Max(240, root.ClientSize.Width - root.Padding.Horizontal - warmPanel.Margin.Horizontal - ScaleLogical(8));
        if (Math.Abs(_lblProfileWarmStatus.MaximumSize.Width - maxW) > 2)
            _lblProfileWarmStatus.MaximumSize = new Size(maxW, 0);
    }

    /// <summary>
    /// 画像页下半区三个列表的行高：先保证每个列表有舒适的最低可见行数（随 DPI 增长），
    /// 页面还有富余高度时按比例分给三个列表，充分利用 2K/4K 屏幕空间。
    /// </summary>
    private void AdjustProfileRowHeights()
    {
        if (_profilePage == null || IsDisposed || !_profilePage.IsHandleCreated) return;
        if (rootLayoutOfProfile() is not { } root) return;
        var rowHeights = root.GetRowHeights();
        if (rowHeights.Length < 8 || rowHeights[4] <= 0) return;

        var headerH = ScaleLogical(26);
        var filesItemH = EstimateListItemHeight(_lstProfileFiles);
        var blockItemH = EstimateListItemHeight(_lstProfileBlocks);
        var filesBase = headerH + filesItemH * 6 + ScaleLogical(10);
        var blocksLabelH = _lblProfileBlocks.GetPreferredSize(new Size(Math.Max(100, root.ClientSize.Width), int.MaxValue)).Height;
        var blocksBase = blocksLabelH + headerH + blockItemH * 3 + ScaleLogical(16);
        var targetsLabelH = ScaleLogical(24);
        var targetsItemH = Math.Max(ScaleLogical(20), _lstProfileTargets.Font.Height + ScaleLogical(5));
        var targetsBase = targetsLabelH + targetsItemH * 3 + ScaleLogical(14);

        var topSum = rowHeights.Take(5).Sum() + root.Padding.Vertical + ScaleLogical(16);
        var baseSum = filesBase + blocksBase + targetsBase;
        var avail = _profilePage.ClientSize.Height - topSum;
        var extra = Math.Max(0, avail - baseSum);

        var h5 = filesBase + (int)Math.Round(extra * 0.50);
        var h6 = blocksBase + (int)Math.Round(extra * 0.30);
        var h7 = targetsBase + (int)Math.Round(extra * 0.20);

        bool changed = false;
        foreach (var (idx, target) in new[] { (5, h5), (6, h6), (7, h7) })
        {
            if (Math.Abs(root.RowStyles[idx].Height - target) >= 2)
            {
                root.RowStyles[idx] = new RowStyle(SizeType.Absolute, target);
                changed = true;
            }
        }
        if (changed) root.PerformLayout();
    }

    private TableLayoutPanel? rootLayoutOfProfile() => _profilePage?.Controls.OfType<TableLayoutPanel>().FirstOrDefault();

    private int EstimateListItemHeight(ListView lv)
    {
        if (lv.Items.Count > 0)
        {
            var h = lv.Items[0].Bounds.Height;
            if (h > 0) return h;
        }
        return Math.Max(ScaleLogical(20), lv.Font.Height + ScaleLogical(7));
    }

    private ProfileRecorder? ActiveProfile => _router?.Profile;

    private ProfileDimension CurrentProfileDimension => _cboProfileDim.SelectedIndex switch
    {
        1 => ProfileDimension.Folder,
        2 => ProfileDimension.Process,
        _ => ProfileDimension.Overall,
    };

    private void RefreshProfileTargetsList()
    {
        _loadingProfileTargets = true;
        try
        {
            _lstProfileTargets.Items.Clear();
            foreach (var target in _options.Profile.Targets)
            {
                var kind = target.IsProcess ? "进程" : "文件夹";
                var block = target.BlockSizeKb is { } kb ? $"{kb} KB" : "跟随全局";
                _lstProfileTargets.Items.Add($"[{kind}] {target.Name}  →  {target.Target}（块大小 {block}）", target.Enabled);
            }
        }
        finally
        {
            _loadingProfileTargets = false;
        }
    }

    private void OnProfileTargetItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_loadingProfileTargets || _profileWarming) return;
        if (e.Index < 0 || e.Index >= _options.Profile.Targets.Count)
        {
            e.NewValue = CheckState.Unchecked;
            return;
        }

        var target = _options.Profile.Targets[e.Index];
        target.Enabled = e.NewValue == CheckState.Checked;
        if (!ReferenceEquals(_pool.Cache.Profile, _options.Profile))
        {
            var other = _pool.Cache.Profile.Targets.FirstOrDefault(t =>
                t.IsProcess == target.IsProcess &&
                string.Equals(t.Target, target.Target, StringComparison.OrdinalIgnoreCase));
            if (other != null) other.Enabled = target.Enabled;
        }
        SavePool();
        AppendLog($"画像目标 {(target.IsProcess ? "进程" : "文件夹")} {target.Target} 已{(target.Enabled ? "启用" : "停用")}（用于“预热已启用目标”）。");
    }

    private void UpdateProfileTargetChoices()
    {
        var dim = CurrentProfileDimension;
        _cboProfileTarget.Items.Clear();
        var profile = ActiveProfile;
        if (dim == ProfileDimension.Overall || profile == null)
        {
            _cboProfileTarget.Enabled = false;
            UpdateProfileActionButtons();
            return;
        }

        _cboProfileTarget.Enabled = true;
        var dimChanged = _lastProfileDim != dim;
        _lastProfileDim = dim;
        var targetText = (_cboProfileTarget.Text ?? string.Empty).Trim();
        var resetTarget = dimChanged || targetText.Length == 0;
        if (dim == ProfileDimension.Folder)
        {
            foreach (var folder in profile.ListFolders(300)) _cboProfileTarget.Items.Add(folder.Path);
            if (resetTarget && _cboProfileTarget.Items.Count > 0) _cboProfileTarget.Text = _cboProfileTarget.Items[0]?.ToString() ?? "\\";
        }
        else
        {
            foreach (var proc in profile.ListProcesses().Take(300)) _cboProfileTarget.Items.Add(proc.Name);
            if (resetTarget && _cboProfileTarget.Items.Count > 0) _cboProfileTarget.Text = _cboProfileTarget.Items[0]?.ToString() ?? "";
        }

        UpdateProfileActionButtons();
    }

    private void UpdateProfileActionButtons()
    {
        var mounted = _router != null && ActiveProfile != null;
        var dim = CurrentProfileDimension;
        _btnProfileExport.Enabled = !_profileImporting && !_cacheSwitchBusy;
        _btnProfileImport.Enabled = !_profileImporting && !_profileWarming;
        _btnProfileWarmCurrent.Enabled = mounted && !_profileImporting && !_profileWarming && dim != ProfileDimension.Overall;
        _btnProfileWarmTargets.Enabled = mounted && !_profileImporting && !_profileWarming;
        _btnProfileWarmSwitch.Enabled = mounted && !_profileImporting && !_profileWarming && dim != ProfileDimension.Overall;
        _btnProfileWarmStop.Visible = _profileWarming;
        _lstProfileTargets.Enabled = !_profileImporting && !_profileWarming;
        _btnProfileSaveFolder.Enabled = mounted && !_profileImporting && !_profileWarming && dim == ProfileDimension.Folder;
        _btnProfileSaveProcess.Enabled = mounted && !_profileImporting && !_profileWarming && dim == ProfileDimension.Process;
    }

    private void RefreshProfileAll()
    {
        RefreshProfileTargetsList();
        UpdateProfileTargetChoices();
        RefreshProfileOverview();
        RunProfileQuery(silent: true);
    }

    private void RefreshProfileOverview()
    {
        var profile = ActiveProfile;
        if (profile == null)
        {
            _lblProfileInfo.Text = _chkProfileEnabled.Checked
                ? "画像：挂载后加载"
                : "画像：未启用（重新挂载后生效）";
            return;
        }

        var overview = profile.GetOverview();
        _lblProfileInfo.Text = $"画像：{(overview.Enabled ? "记录中" : "已关闭")} ｜ 占用 {CacheStatsSnapshot.FormatSize(overview.FileBytes)}" +
                               $" ｜ 文件 {overview.Files} ｜ 块 {overview.Blocks} ｜ 进程 {overview.Processes}";
    }

    private void RunProfileQuery(bool silent)
    {
        if (_profileRefreshing) return;
        var profile = ActiveProfile;
        if (profile == null)
        {
            if (!silent)
                MessageBox.Show(this, "请先挂载虚拟盘，访问画像在挂载后加载。", "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _profileRefreshing = true;
        try
        {
            var dim = CurrentProfileDimension;
            var target = dim == ProfileDimension.Overall ? string.Empty : (_cboProfileTarget.Text ?? string.Empty).Trim();
            if (dim != ProfileDimension.Overall && target.Length == 0)
            {
                _profileOverview.ShowPlaceholder(dim == ProfileDimension.Folder
                    ? "请选择或输入一个文件夹路径（如 \\SteamLibrary\\SomeGame），再点击查询。"
                    : "请选择一个已记录的进程名（如 game.exe），再点击查询。");
                _lstProfileFiles.Items.Clear();
                _lstProfileBlocks.Items.Clear();
                _lblProfileBlocks.Text = "热块列表：在上方选择一个文件后显示最热的前 200 个块。";
                return;
            }

            var view = profile.Query(dim, dim == ProfileDimension.Overall ? null : target, 100);
            var label = dim switch
            {
                ProfileDimension.Folder => $"文件夹 {view.Target}",
                ProfileDimension.Process => $"进程 {view.Target}",
                _ => "整体",
            };
            _profileOverview.ShowData(view, label);

            _profileSelectedPath = _lstProfileFiles.SelectedItems.Count > 0 &&
                                   _lstProfileFiles.SelectedItems[0].Tag is ProfileFileRow selected
                ? selected.Path
                : null;
            double heatMax = 0;
            foreach (var row in view.TopFiles)
            {
                if (row.Heat > heatMax) heatMax = row.Heat;
            }
            _profileHeatMax = heatMax;

            _lstProfileFiles.BeginUpdate();
            _lstProfileFiles.Items.Clear();
            foreach (var row in view.TopFiles)
            {
                var hasBlocks = row.BlockCount > 0;
                var item = new ListViewItem(row.Heat.ToString("0.##"));
                item.SubItems.Add(row.Path);
                item.SubItems.Add(row.OpenCount.ToString());
                item.SubItems.Add(row.ReadOps.ToString());
                item.SubItems.Add(CacheStatsSnapshot.FormatSize(row.ReadBytes));
                item.SubItems.Add(hasBlocks ? row.AvgUtilization.ToString("P0") : "—");
                item.SubItems.Add(hasBlocks ? row.BlockCount.ToString() : "—");
                item.SubItems.Add(BlockSizeAdvisor.FormatTime(row.LastReadSec));
                item.Tag = row;
                item.ToolTipText = $"{row.Path}\r\n热度 {row.Heat:0.##}：按打开次数计分（新近每次打开 +1，14 天半衰期）" +
                                   (hasBlocks
                                       ? $"\r\n平均利用率 {row.AvgUtilization:P1}（{row.BlockCount} 块）"
                                       : "\r\n无块级记录：整文件缓存的小文件，或只被顺序读取过");
                _lstProfileFiles.Items.Add(item);
            }
            _lstProfileFiles.EndUpdate();
            ApplyDpiStretchColumn(_lstProfileFiles);
            ScheduleStretchColumn(_lstProfileFiles);

            if (_profileSelectedPath != null)
            {
                foreach (ListViewItem item in _lstProfileFiles.Items)
                {
                    if (item.Tag is ProfileFileRow row &&
                        string.Equals(row.Path, _profileSelectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Selected = true;
                        item.EnsureVisible();
                        break;
                    }
                }
            }
            else if (_lstProfileFiles.Items.Count > 0)
            {
                _lstProfileFiles.Items[0].Selected = true;
            }
            else
            {
                _lstProfileBlocks.Items.Clear();
                _lblProfileBlocks.Text = "热块列表：没有匹配的文件记录。";
            }
        }
        catch (Exception ex)
        {
            if (!silent) MessageBox.Show(this, "查询访问画像失败：" + ex.Message, "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _profileRefreshing = false;
        }
    }

    private void LoadSelectedProfileBlocks()
    {
        if (_profileRefreshing) return;
        var profile = ActiveProfile;
        if (profile == null || _lstProfileFiles.SelectedItems.Count == 0) return;
        if (_lstProfileFiles.SelectedItems[0].Tag is not ProfileFileRow selectedRow) return;
        var path = selectedRow.Path;

        try
        {
            var rows = profile.GetBlockRows(path, 200);
            _lstProfileBlocks.BeginUpdate();
            _lstProfileBlocks.Items.Clear();
            if (rows.Count == 0)
            {
                _lblProfileBlocks.Text = $"热块列表：{path}（该文件没有块级记录：整文件缓存的小文件，或只被顺序读取过）";
                _lstProfileBlocks.EndUpdate();
                return;
            }

            _lblProfileBlocks.Text = $"热块列表：{path}（最热 {rows.Count} 块，按热度排序）";
            foreach (var block in rows)
            {
                var item = new ListViewItem(block.Index.ToString());
                item.SubItems.Add(block.Offset.ToString());
                item.SubItems.Add(CacheStatsSnapshot.FormatSize(block.BlockSizeBytes));
                item.SubItems.Add(block.Heat.ToString("0.##"));
                item.SubItems.Add(block.ReadOps.ToString());
                item.SubItems.Add(block.Utilization.ToString("P0"));
                item.SubItems.Add(CacheStatsSnapshot.FormatSize(block.UsefulBytes));
                item.SubItems.Add(BlockSizeAdvisor.FormatTime(block.LastReadSec));
                _lstProfileBlocks.Items.Add(item);
            }
            _lstProfileBlocks.EndUpdate();
        }
        catch (Exception ex)
        {
            AppendLog($"读取热块失败：{ex.Message}");
        }
    }

    // ---- 文件列表自绘：热度列（对数相对条）与平均利用率列（利用率条）----

    private void OnProfileFileDrawItem(object? sender, DrawListViewItemEventArgs e)
    {
        // 刻意不在 DrawItem 中刷整行背景：OwnerDraw 下悬停只回调部分子列时，刷整行会把未回调列的文字盖掉。
        // 每一格的背景、文字、条形与底线全部在 DrawSubItem 内一次性画完，杜绝悬停/局部重绘丢字。
        e.DrawDefault = false;
    }

    private void OnProfileFileDrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        e.DrawDefault = false;
        if (e.Item == null || e.SubItem == null) return;

        var g = e.Graphics;
        var bounds = e.Bounds;
        var selected = e.Item.Selected;
        using (var bg = new SolidBrush(selected ? SystemColors.Highlight : _lstProfileFiles.BackColor))
            g.FillRectangle(bg, bounds);
        var foreground = selected ? SystemColors.HighlightText : _lstProfileFiles.ForeColor;

        var row = e.Item.Tag as ProfileFileRow;
        var hasBar = row != null && (e.ColumnIndex == 0 || (e.ColumnIndex == 5 && row.BlockCount > 0));
        var s = Math.Max(1f, (float)(bounds.Height / 21.0));
        var barH = Math.Max(2, (int)Math.Round(2.5 * Math.Min(s, 3.0)));
        var barBottomGap = Math.Max(1, (int)Math.Round(2 * s));
        var textBottomReserve = hasBar ? barH + barBottomGap + Math.Max(2, (int)Math.Round(2 * s)) : 0;

        var padH = Math.Max(3, (int)Math.Round(4 * Math.Min(s, 2.5)));
        var textRect = new Rectangle(bounds.X + padH, bounds.Y + 1,
            Math.Max(4, bounds.Width - padH * 2), Math.Max(8, bounds.Height - 2 - textBottomReserve));
        var align = e.Header?.TextAlign switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left,
        };
        TextRenderer.DrawText(g, e.SubItem.Text, _lstProfileFiles.Font, textRect, foreground,
            align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        if (row != null && e.ColumnIndex == 0)
        {
            DrawProfileCellBar(g, bounds, HeatBarFraction(row.Heat), selected, Color.FromArgb(31, 111, 181));
        }
        else if (row != null && e.ColumnIndex == 5 && row.BlockCount > 0)
        {
            DrawProfileCellBar(g, bounds, Math.Clamp(row.AvgUtilization, 0, 1), selected, UtilBarColor(row.AvgUtilization));
        }

        using var line = new Pen(Color.FromArgb(236, 239, 243));
        g.DrawLine(line, bounds.Left, bounds.Bottom - 1, bounds.Right - 1, bounds.Bottom - 1);
    }

    private double HeatBarFraction(double heat)
    {
        if (heat <= 0 || _profileHeatMax <= 0) return 0;
        // 对数刻度：避免一个超大热度把其余行全部压成看不见。
        return Math.Clamp(Math.Log10(1 + heat) / Math.Log10(1 + _profileHeatMax), 0, 1);
    }

    private void DrawProfileCellBar(Graphics g, Rectangle bounds, double fraction, bool selected, Color color)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var s = Math.Max(1.0, CurrentDpiFactor);
        var barH = Math.Max(2, (int)Math.Round(2.5 * Math.Min(s, 3.0)));
        var gap = Math.Max(1, (int)Math.Round(2 * s));
        var padX = Math.Max(4, (int)Math.Round(6 * s));
        var trackRect = new Rectangle(bounds.X + padX, Math.Max(bounds.Y, bounds.Bottom - barH - gap), Math.Max(4, bounds.Width - padX * 2), barH);
        using var track = new SolidBrush(selected ? Color.FromArgb(110, 255, 255, 255) : Color.FromArgb(232, 236, 241));
        g.FillRectangle(track, trackRect);
        if (fraction <= 0) return;
        var width = (int)Math.Round(trackRect.Width * fraction);
        if (width < 2) width = 2;
        using var fill = new SolidBrush(selected ? Color.White : color);
        g.FillRectangle(fill, trackRect.X, trackRect.Y, Math.Min(trackRect.Width, width), trackRect.Height);
    }

    private static Color UtilBarColor(double utilization) => utilization < 0.25
        ? Color.FromArgb(214, 84, 84)
        : utilization < 0.50
            ? Color.FromArgb(224, 148, 42)
            : utilization < 0.80
                ? Color.FromArgb(74, 134, 209)
                : Color.FromArgb(64, 158, 106);

    private void SaveCurrentProfileTarget(bool folder)
    {
        var dim = CurrentProfileDimension;
        if (folder && dim != ProfileDimension.Folder) return;
        if (!folder && dim != ProfileDimension.Process) return;
        var raw = _cboProfileTarget.Text.Trim();
        if (raw.Length == 0)
        {
            MessageBox.Show(this, "请先选择或输入目标。", "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var target = new ProfileTarget
        {
            Kind = folder ? "folder" : "process",
            Target = raw,
            Name = folder ? ProfileRecorder.NormalizeFolderTarget(raw) : raw,
            Enabled = true,
        };
        target.Normalize();

        var list = _options.Profile.Targets;
        if (list.Any(t => t.IsProcess == target.IsProcess &&
                          string.Equals(t.Target, target.Target, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "该目标已经保存过了。", "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        list.Add(target);
        _pool.Cache.Profile.Targets = list;
        SavePool();
        RefreshProfileTargetsList();
        RefreshDirtyUi();
        AppendLog($"已保存画像目标：{(folder ? "文件夹" : "进程")} {target.Target}（默认勾选启用，可用于“预热已启用目标”；独立块大小后续版本生效）");
    }

    private void ExportProfileFromUi()
    {
        var dim = CurrentProfileDimension;
        var target = dim == ProfileDimension.Overall ? string.Empty : (_cboProfileTarget.Text ?? string.Empty).Trim();
        if (dim != ProfileDimension.Overall && target.Length == 0)
        {
            MessageBox.Show(this, "请先选择或输入目标，再导出该维度的画像。", "导出访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var token = dim == ProfileDimension.Overall ? "all" : SafeProfileFileToken(target);
        using var dialog = new SaveFileDialog
        {
            Title = "导出访问画像",
            Filter = "NasCache 画像 (*.ncp.jsonl)|*.ncp.jsonl|所有文件|*.*",
            FileName = $"nascache-profile-{ProfileExchangeFormat.ToDimString(dim)}-{token}-{DateTime.Now:yyyyMMdd-HHmmss}.ncp.jsonl",
            DefaultExt = "ncp.jsonl",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        ProfileExportResult result;
        try
        {
            var profile = ActiveProfile;
            if (profile != null)
            {
                result = profile.Export(dim, dim == ProfileDimension.Overall ? null : target, dialog.FileName);
            }
            else
            {
                var dir = Path.Combine(NormalizeCacheDirForProfile(), "profiles", "v1");
                using var log = new Log(null, LogLevel.Error, false);
                using var temp = new ProfileRecorder(_options.Profile, dir, log, _options.BlockSizeKb);
                temp.Initialize();
                result = temp.Export(dim, dim == ProfileDimension.Overall ? null : target, dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!result.Ok)
        {
            MessageBox.Show(this, "导出失败：" + result.Error, "导出访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var label = dim switch
        {
            ProfileDimension.Folder => $"文件夹 {result.Target}",
            ProfileDimension.Process => $"进程 {result.Target}",
            _ => "整体",
        };
        var shareText = dim == ProfileDimension.Process
            ? "此文件可分享给其他用户导入，并按该进程预热。"
            : "此文件仅限本机使用（含 machineId 绑定），请勿分享给他人。";
        MessageBox.Show(this,
            $"已导出访问画像（{label}）：\r\n{result.Path}\r\n\r\n" +
            $"文件 {result.Files} | 块 {result.Blocks} | 进程 {result.Processes} | {CacheStatsSnapshot.FormatSize(result.Bytes)}\r\n{shareText}",
            "导出访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
        AppendLog($"已导出访问画像（{label}）：{result.Path}（{result.Files} 文件 / {result.Blocks} 块 / {result.Processes} 进程，{CacheStatsSnapshot.FormatSize(result.Bytes)}）");
    }

    private async void ImportProfileFromUi()
    {
        if (_profileImporting || _profileWarming) return;
        using var dialog = new OpenFileDialog
        {
            Title = "导入访问画像",
            Filter = "NasCache 画像 (*.ncp.jsonl;*.jsonl)|*.ncp.jsonl;*.jsonl|所有文件|*.*",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var file = dialog.FileName;
        ProfileRecorder? profile = ActiveProfile;
        ProfileRecorder? temp = null;
        Log? tempLog = null;
        if (profile == null)
        {
            tempLog = new Log(null, LogLevel.Error, false);
            var dir = Path.Combine(NormalizeCacheDirForProfile(), "profiles", "v1");
            temp = new ProfileRecorder(_options.Profile, dir, tempLog, _options.BlockSizeKb);
            temp.Initialize();
            profile = temp;
        }

        _profileImporting = true;
        UpdateProfileActionButtons();
        try
        {
            var preview = profile.Import(file, dryRun: true);
            if (!preview.Ok)
            {
                MessageBox.Show(this, "导入失败：" + preview.Error, "导入访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var text = FormatImportPreview(file, preview) +
                       "\r\n\r\n导入仅补充本地缺失的记录，不覆盖已有统计，不修改归属进程名；\r\n超过 90 天的记录不导入热度。确认导入吗？";
            if (MessageBox.Show(this, text, "导入访问画像", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button1) != DialogResult.Yes)
                return;

            var profileToUse = profile;
            var result = await Task.Run(() => profileToUse.Import(file, dryRun: false));
            if (!result.Ok)
            {
                MessageBox.Show(this, "导入失败：" + result.Error, "导入访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var summary = FormatImportResult(result);
            MessageBox.Show(this, summary + (result.DiskWriteFailed
                    ? "\r\n\r\n警告：内存已导入，但落盘失败；请检查缓存盘空间，稍后会由后台重试。"
                    : string.Empty),
                "导入访问画像", MessageBoxButtons.OK,
                result.DiskWriteFailed ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            AppendLog("导入访问画像：" + summary.Replace("\r\n", "；"));
            _profileSelectedPath = null;
            RefreshProfileAll();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：" + ex.Message, "导入访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _profileImporting = false;
            UpdateProfileActionButtons();
            try { temp?.Dispose(); } catch { /* ignore */ }
            tempLog?.Dispose();
        }
    }

    private static string FormatImportPreview(string file, ProfileImportResult preview)
    {
        var header = preview.Header;
        if (header == null) return string.Empty;
        var dim = header.Dimension switch
        {
            ProfileDimension.Folder => $"文件夹 {header.Target}",
            ProfileDimension.Process => $"进程 {header.Target}",
            _ => "整体",
        };
        var machine = header.Dimension == ProfileDimension.Process ? "未绑定（可跨机导入）" : header.MachineId;
        var created = header.CreatedSec > 0
            ? DateTimeOffset.FromUnixTimeSeconds(header.CreatedSec).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "未知";
        return $"文件：{Path.GetFileName(file)}\r\n" +
               $"维度：{dim}\r\n来源机器：{machine}\r\n导出时间：{created}（程序 {header.App}）\r\n" +
               $"声明记录：文件 {header.Files} | 块 {header.Blocks} | 进程 {header.Processes}（坏行 {preview.SkippedBadLines}）\r\n" +
               $"预计补充：文件 {preview.NewFiles} | 块 {preview.NewBlocks} | 进程归属 {preview.MergedAttributions} | 进程 {preview.NewProcesses}\r\n" +
               $"跳过：旧版本块 {preview.SkippedOldVersionBlocks} | 超上限块 {preview.SkippedLimitBlocks} | 超 90 天热度清零 {preview.StaleHeatCleared}";
    }

    private static string FormatImportResult(ProfileImportResult result) =>
        $"导入完成：新增文件 {result.NewFiles} | 新增块 {result.NewBlocks} | 补入进程归属 {result.MergedAttributions} | 新增进程 {result.NewProcesses}\r\n" +
        $"跳过：坏行 {result.SkippedBadLines} | 旧版本块 {result.SkippedOldVersionBlocks} | 超上限块 {result.SkippedLimitBlocks} | 超 90 天热度清零 {result.StaleHeatCleared} | 裁剪 文件 {result.TrimmedFiles} / 块 {result.TrimmedBlocks}\r\n" +
        $"本地画像现有：文件 {result.LocalFilesAfter} | 块 {result.LocalBlocksAfter} | 进程 {result.LocalProcessesAfter}";

    private void StartProfileWarm(bool targets)
    {
        if (_profileWarming || _cacheSwitchBusy) return;
        const string title = "按画像预热";
        if (_router == null || ActiveProfile == null)
        {
            MessageBox.Show(this, "请先挂载虚拟盘，再按画像预热。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_profileImporting)
        {
            MessageBox.Show(this, "正在导入访问画像，请稍候再预热。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var dim = CurrentProfileDimension;
        var target = (_cboProfileTarget.Text ?? string.Empty).Trim();
        if (!targets)
        {
            if (dim == ProfileDimension.Overall)
            {
                MessageBox.Show(this, "按画像预热只支持“按文件夹”或“按进程”，请切换查看维度并选择目标。", title,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (target.Length == 0)
            {
                MessageBox.Show(this, "请先选择或输入目标，再开始预热。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        }

        var router = _router;
        var cts = new CancellationTokenSource();
        _profileWarmCts = cts;
        _profileWarming = true;
        _lblProfileWarmStatus.Text = targets ? "预热已启用目标：准备中…" : $"预热 {target}：准备中…";
        _profileWarmBar.Style = ProgressBarStyle.Marquee;
        _profileWarmBar.Value = 0;
        UpdateProfileActionButtons();

        var options = new ProfileWarmOptions
        {
            CancellationToken = cts.Token,
            Progress = p =>
            {
                var label = p.Dimension == ProfileDimension.Process ? $"进程 {p.Target}" : $"文件夹 {p.Target}";
                var pct = p.FilesTotal > 0 ? (int)Math.Round(100.0 * p.FilesDone / p.FilesTotal) : 0;
                var text = $"预热中 [{label}] {p.FilesDone}/{p.FilesTotal}（{pct}%），热块 {p.BlocksWarmed}，已写入 {CacheStatsSnapshot.FormatSize(p.Bytes)}";
                SafeInvoke(() =>
                {
                    if (!_profileWarming) return;
                    if (p.FilesTotal > 0)
                    {
                        _profileWarmBar.Style = ProgressBarStyle.Continuous;
                        _profileWarmBar.Maximum = p.FilesTotal;
                        _profileWarmBar.Value = Math.Clamp(p.FilesDone, 0, p.FilesTotal);
                    }
                    _lblProfileWarmStatus.Text = text;
                });
            },
        };
        AppendLog(targets
            ? "开始按画像预热已启用目标（后台进行，读取不计入画像）..."
            : $"开始按画像预热 {target}（后台进行，读取不计入画像）...");

        Task.Run(() =>
        {
            try
            {
                if (targets)
                {
                    var results = ProfileWarmer.WarmTargets(router, options);
                    SafeInvoke(() => FinishProfileWarm(results, null));
                }
                else
                {
                    var result = dim == ProfileDimension.Folder
                        ? ProfileWarmer.WarmFolder(router, target, options)
                        : ProfileWarmer.WarmProcess(router, target, options);
                    SafeInvoke(() => FinishProfileWarm(new List<ProfileWarmResult> { result }, null));
                }
            }
            catch (Exception ex)
            {
                SafeInvoke(() => FinishProfileWarm(null, ex));
            }
        });
    }

    private void FinishProfileWarm(List<ProfileWarmResult>? results, Exception? error)
    {
        _profileWarming = false;
        var cts = _profileWarmCts;
        _profileWarmCts = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch { /* ignore */ }
        _profileWarmBar.Style = ProgressBarStyle.Continuous;
        _profileWarmBar.Value = 0;
        UpdateProfileActionButtons();

        if (error != null)
        {
            _lblProfileWarmStatus.Text = "预热失败。";
            AppendLog("按画像预热失败：" + error.Message);
            MessageBox.Show(this, "按画像预热失败：" + error.Message, "按画像预热", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (results == null || results.Count == 0)
        {
            _lblProfileWarmStatus.Text = "没有可预热的文件。";
            return;
        }

        var anyCandidates = false;
        var canceled = false;
        var lines = new List<string>();
        foreach (var result in results)
        {
            var text = FormatWarmResult(result);
            lines.Add(text);
            AppendLog("按画像预热：" + text.Replace("\r\n", "；"));
            if (result.Canceled) canceled = true;
            if (result.Ok && !result.NoCandidates) anyCandidates = true;
        }

        _lblProfileWarmStatus.Text = canceled ? "预热已取消（完成部分有效）。" : anyCandidates ? "预热完成。" : "没有可预热的文件。";
        MessageBox.Show(this, string.Join("\r\n\r\n", lines), "按画像预热",
            MessageBoxButtons.OK, anyCandidates ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    /// <summary>
    /// 一键预热加速（卸载切换版）：弹一次确认 → 卸载虚拟盘 → 用临时 PoolRouter 做差量切换预热 → 按原配置快照重挂原盘符。
    /// 卸载期间没有任何前台进程能访问虚拟盘，从根上避免并发读写导致缓存回写、LRU 倒挂和带宽争抢。
    /// </summary>
    private void StartSwitchWarm()
    {
        const string title = "一键预热加速";
        if (_profileWarming || _cacheSwitchBusy) return;
        if (_router == null || _instance == null || _activePool == null || ActiveProfile == null)
        {
            MessageBox.Show(this, "请先挂载虚拟盘，再使用一键预热加速（它需要暂时卸载并重新挂载虚拟盘）。",
                title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_profileImporting)
        {
            MessageBox.Show(this, "正在导入访问画像，请稍候再预热。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var dim = CurrentProfileDimension;
        var target = (_cboProfileTarget.Text ?? string.Empty).Trim();
        if (dim == ProfileDimension.Overall)
        {
            MessageBox.Show(this, "一键预热加速需要指定游戏目标：请把查看维度切换为“按文件夹”或“按进程”，并选择目标。",
                title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (target.Length == 0)
        {
            MessageBox.Show(this, "请先选择或输入目标，再开始预热。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ProfileSwitchPlan switchPlan;
        ProfileSwitchPreview preview;
        PoolOptions poolSnapshot;
        try
        {
            switchPlan = ProfileWarmer.BuildSwitchPlan(_router, dim, target);
            if (switchPlan.FilesMatched == 0)
            {
                MessageBox.Show(this,
                    $"目标「{target}」在访问画像中没有匹配的文件记录。\n\n未卸载虚拟盘、也未改动任何缓存。",
                    title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            preview = ProfileWarmer.PreviewSwitch(_router, switchPlan);
            poolSnapshot = ClonePoolOptions(_activePool);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "生成预热计划失败：" + ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var label = dim == ProfileDimension.Process ? "进程" : "文件夹";
        string cacheLine;
        if (preview.HasAnythingToRemove)
        {
            cacheLine =
                $"缓存切换计划：\r\n" +
                $"  保留不动（已属于目标）：{preview.KeepFiles} 个整文件、{preview.KeepChunks} 个热块，共 {CacheStatsSnapshot.FormatSize(preview.KeepBytes)}\r\n" +
                $"  清理无关旧缓存：{preview.RemoveFiles} 个整文件、{preview.RemoveChunks} 个热块，释放 {CacheStatsSnapshot.FormatSize(preview.RemoveBytes)}\r\n" +
                $"  随后按热度补写缺失数据：预计约 {CacheStatsSnapshot.FormatSize(preview.EstimatedNewBytes)}（受 SSD 容量预算限制）";
        }
        else if (preview.HasCachedData)
        {
            cacheLine = $"当前缓存已全部属于目标范围、无需清理旧数据；随后按热度补齐缺失部分（预计约 {CacheStatsSnapshot.FormatSize(preview.EstimatedNewBytes)}）。";
        }
        else
        {
            cacheLine = $"当前 SSD 缓存为空、无需清理旧数据；随后直接预热目标「{switchPlan.Target}」的画像数据（预计约 {CacheStatsSnapshot.FormatSize(preview.EstimatedNewBytes)}）。";
        }

        var confirmText =
            $"预热目标（{label}）：{switchPlan.Target}\r\n\r\n" +
            $"一键预热加速期间将暂时卸载虚拟盘（{poolSnapshot.MountPoint}\\），完成后自动重新挂载到原盘符。\r\n\r\n" +
            "请确保已完全退出正在使用虚拟盘的游戏和软件（包括后台启动器）。若有程序仍在占用，卸载后该程序可能出现读取错误或崩溃。\r\n\r\n" +
            cacheLine + "\r\n\r\n" +
            "确定现在卸载虚拟盘并继续吗？";

        if (MessageBox.Show(this, confirmText, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        _cacheSwitchBusy = true;
        AppendLog($"一键预热加速：用户已确认，正在卸载虚拟盘 {poolSnapshot.MountPoint}\\ 以独占方式切换缓存…");
        Unmount();
        // Unmount 已释放旧 Router、块写入线程与 Dokan 实例，并把 _activePool 置空；界面按钮仍由 _cacheSwitchBusy 锁住。

        _profileWarming = true;
        var cts = new CancellationTokenSource();
        _profileWarmCts = cts;
        _lblProfileWarmStatus.Text = "一键预热加速：虚拟盘已卸载，正在初始化缓存引擎…";
        _profileWarmBar.Style = ProgressBarStyle.Marquee;
        _profileWarmBar.Value = 0;
        UpdateProfileActionButtons();
        UpdateButtons();
        RefreshDirtyUi();

        var options = new ProfileWarmOptions
        {
            CancellationToken = cts.Token,
            Progress = p =>
            {
                var itemLabel = p.Dimension == ProfileDimension.Process ? $"进程 {p.Target}" : $"文件夹 {p.Target}";
                var pct = p.FilesTotal > 0 ? (int)Math.Round(100.0 * p.FilesDone / p.FilesTotal) : 0;
                var text = $"一键预热加速中 [{itemLabel}] {p.FilesDone}/{p.FilesTotal}（{pct}%），已写入 {CacheStatsSnapshot.FormatSize(p.Bytes)}（盘未挂载）";
                SafeInvoke(() =>
                {
                    if (!_profileWarming) return;
                    if (p.FilesTotal > 0)
                    {
                        _profileWarmBar.Style = ProgressBarStyle.Continuous;
                        _profileWarmBar.Maximum = p.FilesTotal;
                        _profileWarmBar.Value = Math.Clamp(p.FilesDone, 0, p.FilesTotal);
                    }
                    _lblProfileWarmStatus.Text = text;
                });
            },
        };
        AppendLog($"开始一键预热加速 {label}「{switchPlan.Target}」（虚拟盘已卸载，独占式差量切换，读取不计入画像）...");

        Task.Run(() =>
        {
            ProfileSwitchResult? switchResult = null;
            Exception? failure = null;
            try
            {
                var tempPool = ClonePoolOptions(poolSnapshot);
                using (var tempLog = new Log(tempPool.Cache.EffectiveLogFile, Log.ParseLevel(tempPool.Cache.LogLevel), false))
                {
                    try
                    {
                        // 独立作用域确保先 Dispose 临时引擎（排空块队列、关闭句柄）再触发重挂载
                        using (var tempRouter = new PoolRouter(tempPool, tempLog))
                        {
                            tempRouter.Initialize();
                            switchResult = ProfileWarmer.SwitchToTarget(tempRouter, switchPlan, options,
                                stageStatus: text => SafeInvoke(() =>
                                {
                                    if (_profileWarming) _lblProfileWarmStatus.Text = text;
                                }));
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                }
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }

            var resultCopy = switchResult;
            SafeInvoke(() => CompleteSwitchWarmWithRemount(poolSnapshot, resultCopy, failure));
        });
    }

    /// <summary>在 UI 线程执行：无论预热成功/取消/异常都按快照重挂原盘符，然后恢复界面并汇报结果。</summary>
    private void CompleteSwitchWarmWithRemount(PoolOptions poolSnapshot, ProfileSwitchResult? switchResult, Exception? warmError)
    {
        _profileWarming = false;
        var cts = _profileWarmCts;
        _profileWarmCts = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch { /* ignore */ }
        _profileWarmBar.Style = ProgressBarStyle.Marquee;
        _lblProfileWarmStatus.Text = $"正在重新挂载虚拟盘（{poolSnapshot.MountPoint}\\）…";
        AppendLog($"一键预热加速：预热阶段结束，正在按原配置快照重新挂载 {poolSnapshot.MountPoint}\\ …");

        var remounted = false;
        try
        {
            remounted = MountOrRemount(silent: true, confirmed: true, overridePool: poolSnapshot, persistSettings: false);
        }
        catch (Exception ex)
        {
            AppendLog("一键预热加速重新挂载异常：" + ex.Message);
        }

        _cacheSwitchBusy = false;
        UpdateButtons();
        RefreshDirtyUi();
        UpdateStatus();
        _profileWarmBar.Style = ProgressBarStyle.Continuous;
        _profileWarmBar.Value = 0;
        UpdateProfileActionButtons();

        const string title = "一键预热加速";
        if (warmError != null)
        {
            AppendLog(title + "失败：" + warmError.Message);
            var remountNote = remounted ? "虚拟盘已重新挂载回原盘符。" : "注意：虚拟盘自动重新挂载失败（可能盘符被占用或驱动异常），请点击界面底部“挂载”按钮手动恢复。";
            _lblProfileWarmStatus.Text = remounted ? "一键预热加速失败（已重新挂载虚拟盘）。" : "预热失败且自动重挂失败，请手动点“挂载”。";
            MessageBox.Show(this, $"一键预热加速失败：{warmError.Message}\r\n\r\n{remountNote}",
                title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (switchResult == null)
        {
            _lblProfileWarmStatus.Text = "没有可预热的文件。";
            MessageBox.Show(this, "没有可预热的文件。" + (remounted ? "" : "\r\n\r\n注意：虚拟盘自动重挂失败，请点击“挂载”。"),
                title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var warm = switchResult.Warm;
        var warmText = FormatWarmResult(warm);
        AppendLog(title + "：" + warmText.Replace("\r\n", "；"));

        var canceled = switchResult.Canceled || warm.Canceled;
        var anyCandidates = warm.Ok && !warm.NoCandidates;
        var summaryLine = canceled
            ? $"已取消：保留 {CacheStatsSnapshot.FormatSize(switchResult.KeptBytes)}，已清理 {CacheStatsSnapshot.FormatSize(switchResult.RemovedBytes)}，新写入 {CacheStatsSnapshot.FormatSize(warm.Bytes)}。"
            : $"完成：保留 {CacheStatsSnapshot.FormatSize(switchResult.KeptBytes)}、清理 {CacheStatsSnapshot.FormatSize(switchResult.RemovedBytes)}、新写入 {CacheStatsSnapshot.FormatSize(warm.Bytes)}。";

        if (remounted)
        {
            _lblProfileWarmStatus.Text = canceled
                ? summaryLine + "（已取消并重新挂载）"
                : summaryLine;
        }
        else
        {
            _lblProfileWarmStatus.Text = "自动重新挂载失败，请点击底栏“挂载”恢复虚拟盘。";
        }

        var header =
            (remounted
                ? $"虚拟盘已自动重新挂载到原盘符（{poolSnapshot.MountPoint}\\），挂载与前台读取已恢复。\r\n"
                : "注意：虚拟盘自动重新挂载失败，请点击底栏“挂载”按钮手动恢复！\r\n") +
            $"已按目标画像完成独占式差量切换（卸载期间无外部并发读写，已保留数据未重复读取）：\r\n" +
            $"保留已有目标数据：{switchResult.KeptFiles} 个整文件、{switchResult.KeptChunks} 个热块（{CacheStatsSnapshot.FormatSize(switchResult.KeptBytes)}）\r\n" +
            $"清理无关旧缓存：{switchResult.RemovedFiles} 个整文件、{switchResult.RemovedChunks} 个热块（释放 {CacheStatsSnapshot.FormatSize(switchResult.RemovedBytes)}）\r\n\r\n";
        AppendLog(remounted ? "一键预热加速：虚拟盘已重新挂载完成。" : "一键预热加速：警告，自动重新挂载未完成。");
        MessageBox.Show(this, header + warmText, title, MessageBoxButtons.OK,
            !remounted || !anyCandidates ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    private static PoolOptions ClonePoolOptions(PoolOptions source)
    {
        var json = JsonSerializer.Serialize(source, CacheOptions.JsonOptions);
        var clone = JsonSerializer.Deserialize<PoolOptions>(json, CacheOptions.JsonOptions) ?? new PoolOptions();
        clone.Normalize();
        return clone;
    }

    private static string FormatWarmResult(ProfileWarmResult result)
    {
        var label = result.Dimension switch
        {
            ProfileDimension.Process => $"进程 {result.Target}",
            ProfileDimension.Folder => $"文件夹 {result.Target}",
            _ => "目标",
        };
        if (!result.Ok) return $"{label}：预热失败：{result.Error}";
        if (result.NoCandidates)
            return $"{label}：{(result.FilesMatched == 0 ? "画像中没有匹配的记录" : "没有可预热的文件")}";
        var extra = result.Canceled ? "，已取消（完成部分有效）" : string.Empty;
        var budgetNote = result.BudgetLimited
            ? $"；已达容量预算跳过 文件 {result.FilesSkippedBudget} / 热块 {result.BlocksSkippedBudget}"
            : string.Empty;
        return $"{label}：匹配 {result.FilesMatched} 个文件，本次计划 {result.FilesPlanned}，预热 {result.FilesWarmed} 个" +
               $"（跳过 已缓存 {result.FilesSkippedCached}/已更新 {result.FilesSkippedUpdated}/缺失 {result.FilesSkippedMissing}/离线 {result.FilesSkippedOffline}/空 {result.FilesSkippedEmpty}/无热块 {result.FilesSkippedNoBlocks}）；" +
               $"热块 计划 {result.BlocksPlanned}，本次预热 {result.BlocksWarmed}，已缓存 {result.BlocksSkippedCached}，失败 {result.BlocksFailed}；" +
               $"读取 {CacheStatsSnapshot.FormatSize(result.Bytes)}，用时 {result.ElapsedMs} ms{extra}{budgetNote}";
    }

    private static string SafeProfileFileToken(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var ch in text.Trim('\\', '/'))
        {
            if (ch is '\\' or '/') builder.Append('_');
            else if (Array.IndexOf(invalid, ch) >= 0) builder.Append('_');
            else builder.Append(ch);
            if (builder.Length >= 40) break;
        }
        var token = builder.ToString().Trim('_', '.', ' ');
        return token.Length == 0 ? "target" : token;
    }

    private void ClearAllProfileFromUi()
    {
        if (_profileWarming || _profileImporting)
        {
            MessageBox.Show(this, "访问画像正在预热或导入，请先等待完成后再清空。", "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var confirm = MessageBox.Show(this,
            "确定要清空全部访问画像吗？\r\n\r\n包括所有文件/块的历史读取统计、块利用率与进程归属，清空后无法恢复。\r\n（不会影响缓存数据本身）",
            "清空访问画像", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        try
        {
            var profile = ActiveProfile;
            if (profile != null)
            {
                profile.ClearAll();
            }
            else
            {
                var dir = Path.Combine(NormalizeCacheDirForProfile(), "profiles", "v1");
                using var log = new Log(null, LogLevel.Error, false);
                using var temp = new ProfileRecorder(_options.Profile, dir, log, _options.BlockSizeKb);
                temp.ClearAll();
            }
            _profileSelectedPath = null;
            _lstProfileFiles.Items.Clear();
            _lstProfileBlocks.Items.Clear();
            _profileOverview.ShowPlaceholder("访问画像已清空。");
            RefreshProfileOverview();
            AppendLog("访问画像已清空。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "清空访问画像失败：" + ex.Message, "访问画像", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string NormalizeCacheDirForProfile()
    {
        var dir = string.IsNullOrWhiteSpace(_options.CacheDirectory)
            ? Path.Combine(DataDirectory, "cache")
            : _options.CacheDirectory.Trim();
        try { return Path.GetFullPath(dir); } catch { return dir; }
    }

    private bool IsProfileTabActive => _profilePage != null && _tabs?.SelectedTab == _profilePage;

    private GroupBox BuildLogGroup()
    {
        var group = new GroupBox
        {
            Text = "运行日志",
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 2, 8, 6),
            Margin = new Padding(0, 6, 0, 0),
        };

        _txtLog.Dock = DockStyle.Fill;
        _txtLog.Multiline = true;
        _txtLog.ReadOnly = true;
        _txtLog.ScrollBars = ScrollBars.Vertical;
        _txtLog.Font = new Font("Consolas", 9F);
        _txtLog.BackColor = Color.White;
        _txtLog.BorderStyle = BorderStyle.None;
        group.Controls.Add(_txtLog);
        return group;
    }

    private Control BuildButtonBar()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(0, 48),
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 8, 12, 8),
            WrapContents = false,
        };

        _btnMount.Text = "挂载";
        _btnMount.Size = new Size(110, 32);
        _btnMount.Click += (_, _) => MountOrRemount();
        bar.Controls.Add(_btnMount);

        _btnApply.Text = "应用设置";
        _btnApply.Size = new Size(100, 32);
        _btnApply.Enabled = false;
        _btnApply.Click += (_, _) => ApplyChanges();
        var tips = new ToolTip();
        tips.SetToolTip(_btnApply, "把界面上的设置保存到配置并让它生效；已挂载时会询问是否重新挂载。");
        bar.Controls.Add(_btnApply);

        _btnUnmount.Text = "卸载";
        _btnUnmount.Size = new Size(84, 32);
        _btnUnmount.Click += (_, _) => UnmountByUser();
        bar.Controls.Add(_btnUnmount);

        _btnPurgeCache.Text = "清空缓存";
        _btnPurgeCache.Size = new Size(96, 32);
        _btnPurgeCache.Click += (_, _) => PurgeCache();
        bar.Controls.Add(_btnPurgeCache);

        _btnLogToggle.Text = "显示日志";
        _btnLogToggle.Size = new Size(96, 32);
        _btnLogToggle.Click += (_, _) => ToggleLogPanel();
        bar.Controls.Add(_btnLogToggle);

        _lblDirty.AutoSize = true;
        _lblDirty.Text = "设置已应用";
        _lblDirty.ForeColor = Color.FromArgb(110, 110, 110);
        _lblDirty.Margin = new Padding(0, 8, 16, 0);
        bar.Controls.Add(_lblDirty);

        return bar;
    }

    private void ToggleLogPanel()
    {
        if (_rootLayout == null || _logGroup == null) return;

        _logVisible = !_logVisible;
        _logGroup.Visible = _logVisible;
        UpdateLogRowHeight();
        _btnLogToggle.Text = _logVisible ? "隐藏日志" : "显示日志";

        if (_logVisible)
        {
            _txtLog.SelectionStart = _txtLog.TextLength;
            _txtLog.ScrollToCaret();
        }
    }

    // ================= Tab 一：存储布局 =================

    private TabPage BuildStoragePage()
    {
        var page = new TabPage("存储布局") { AutoScroll = true, Padding = new Padding(0) };
        var grid = CreateGrid();

        _cboMount.DropDownStyle = ComboBoxStyle.DropDown;
        _cboMount.Width = 96;
        AddRow(grid, "挂载盘符：", WithHint(_cboMount, "程序访问这个盘符时才会走缓存"),
            "挂载后所有程序在这个盘里看到的是多个后端合并后的内容。");

        AddRow(grid, "后端目录：", BuildBackendPanel(),
            "按列表顺序填充；本地磁盘、移动硬盘、网络共享可以混合添加。网络与 USB 默认只读。",
            height: 190);

        _cboPlacement.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboPlacement.Width = 240;
        _cboPlacement.Items.Add("顺序填充（填满当前后端再用下一个）");
        _cboPlacement.Items.Add("选剩余空间最多（按字节均衡）");
        _cboPlacement.SelectedIndex = 0;
        _cboPlacement.SelectedIndexChanged += (_, _) =>
        {
            if (_loading) return;
            _pool.Placement = _cboPlacement.SelectedIndex == 1
                ? PlacementPolicy.MostFree
                : PlacementPolicy.Sequential;
            SavePool();
        };
        AddRow(grid, "放置策略：", FlowRow(_cboPlacement),
            "只决定新建文件落在哪个后端；文件一旦落地就不再迁移。");

        _numReserveGb.Width = 90;
        _numReserveGb.Minimum = 0;
        _numReserveGb.Maximum = 100000;
        _numReserveGb.Increment = 1;
        _numReserveGb.Value = 0;
        _numReserveGb.ValueChanged += (_, _) =>
        {
            if (_loading) return;
            _pool.ReserveBytes = _numReserveGb.Value > 0
                ? (long)(_numReserveGb.Value * 1024m * 1024m * 1024m)
                : null;
            SavePool();
        };
        AddRow(grid, "每后端预留：",
            WithHint(WithUnit(_numReserveGb, "GB"), "0 = 自动按 max(10GB, 1%)"),
            "后端剩余空间低于预留值时不再写入新文件，避免写到一半磁盘已满。");

        page.Controls.Add(grid);
        return page;
    }

    /// <summary>后端列表 + 右侧操作按钮。</summary>
    private Control BuildBackendPanel()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 162F));

        _lstBackends.View = View.Details;
        _lstBackends.FullRowSelect = true;
        _lstBackends.GridLines = true;
        _lstBackends.MultiSelect = false;
        _lstBackends.HideSelection = false;
        _lstBackends.Dock = DockStyle.Fill;
        _lstBackends.Margin = new Padding(0, 2, 8, 2);
        _lstBackends.Columns.Add("路径", 210);
        _lstBackends.Columns.Add("类型", 64);
        _lstBackends.Columns.Add("模式", 52);
        _lstBackends.Columns.Add("可用 / 总量", 128);
        SetupDpiColumns(_lstBackends, new[] { 210, 64, 52, 128 }, stretchColumnIndex: 0);
        _lstBackends.SelectedIndexChanged += (_, _) => UpdateButtons();
        _lstBackends.DoubleClick += (_, _) => ToggleSelectedReadOnly();

        var side = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = Padding.Empty,
        };

        _txtBackendInput.Width = 146;
        _txtBackendInput.Margin = new Padding(0, 2, 0, 4);
        _txtBackendInput.PlaceholderText = @"D:\Games 或 \\NAS\Share";

        var btnAdd = new Button { Text = "添加目录...", Size = new Size(146, 27), Margin = new Padding(0, 0, 0, 4) };
        btnAdd.Click += (_, _) => AddBackendInteractive();

        var btnAddTyped = new Button { Text = "添加输入的路径", Size = new Size(146, 27), Margin = new Padding(0, 0, 0, 4) };
        btnAddTyped.Click += (_, _) => AddBackendFromText();

        _btnRemoveBackend.Text = "移除选中";
        _btnRemoveBackend.Size = new Size(146, 27);
        _btnRemoveBackend.Margin = new Padding(0, 0, 0, 4);
        _btnRemoveBackend.Click += (_, _) => RemoveSelectedBackend();

        _btnToggleReadOnly.Text = "切换只读/读写";
        _btnToggleReadOnly.Size = new Size(146, 27);
        _btnToggleReadOnly.Margin = new Padding(0, 0, 0, 4);
        _btnToggleReadOnly.Click += (_, _) => ToggleSelectedReadOnly();

        var btnUp = new Button { Text = "上移", Size = new Size(70, 26), Margin = new Padding(0, 0, 4, 0) };
        btnUp.Click += (_, _) => MoveSelected(-1);
        var btnDown = new Button { Text = "下移", Size = new Size(70, 26), Margin = new Padding(0, 0, 0, 0) };
        btnDown.Click += (_, _) => MoveSelected(1);
        var orderRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 0),
        };
        orderRow.Controls.Add(btnUp);
        orderRow.Controls.Add(btnDown);

        side.Controls.Add(_txtBackendInput);
        side.Controls.Add(btnAdd);
        side.Controls.Add(btnAddTyped);
        side.Controls.Add(_btnRemoveBackend);
        side.Controls.Add(_btnToggleReadOnly);
        side.Controls.Add(orderRow);

        layout.Controls.Add(_lstBackends, 0, 0);
        layout.Controls.Add(side, 1, 0);

        // 右侧按钮堆叠高度随 DPI 变化时，行最小高度同步增长，避免 AutoSize/固定行把底部按钮挤掉
        void SyncBackendMinHeight()
        {
            var colW = Math.Max(ScaleLogical(120), side.Width);
            var sideH = side.GetPreferredSize(new Size(colW, int.MaxValue)).Height;
            var minH = Math.Max(ScaleLogical(180), sideH + ScaleLogical(4));
            if (Math.Abs(layout.MinimumSize.Height - minH) > 1)
                layout.MinimumSize = new Size(0, minH);
        }
        layout.SizeChanged += (_, _) => SyncBackendMinHeight();
        side.Resize += (_, _) => SyncBackendMinHeight();
        layout.HandleCreated += (_, _) => SyncBackendMinHeight();
        return layout;
    }

    // ================= Tab 二：缓存策略 =================

    private TabPage BuildCachePage()
    {
        var page = new TabPage("缓存策略") { AutoScroll = true, Padding = new Padding(0) };
        var grid = CreateGrid();

        var btnBrowseCache = new Button { Text = "选择...", Size = new Size(64, 27) };
        btnBrowseCache.Click += (_, _) => BrowseCacheDirectory();
        _txtCacheDir.Width = 420;
        AddRow(grid, "SSD 缓存目录：", FlowRow(_txtCacheDir, btnBrowseCache),
            "必须放在本地磁盘，建议 SSD。多个后端共用这一个目录，各自分文件夹。");

        _rdoSsdOnly.Text = "只用 SSD（二级）";
        _rdoSsdOnly.AutoSize = true;
        _rdoRamSsd.Text = "内存（一级）+ SSD（二级）";
        _rdoRamSsd.AutoSize = true;
        _rdoRamSsd.Checked = true;
        AddRow(grid, "缓存层级：", FlowRow(_rdoSsdOnly, _rdoRamSsd),
            "内存层命中最快但断电即失；SSD 层重启后仍然保留。");

        _numSsdGb.Width = 80;
        _numSsdGb.Minimum = 1;
        _numSsdGb.Maximum = 10000;
        _numSsdGb.Value = 5;
        _numRamMb.Width = 92;
        _numRamMb.Minimum = 0;
        _numRamMb.Maximum = 262144;
        _numRamMb.Increment = 256;
        _numRamMb.Value = 1024;
        AddRow(grid, "容量上限：",
            FlowRow(NewLabel("SSD"), _numSsdGb, NewLabel("GB"), NewLabel("（每后端）"),
                Spacer(20), NewLabel("内存"), _numRamMb, NewLabel("MB"), NewLabel("（每后端）")),
            "每个后端各自一个缓存目录，这里填的是单个后端的上限；N 个后端最多占用 N 倍。超过上限按最近最少使用淘汰，不影响后端原始数据。");

        _lblRatioHint.AutoSize = true;
        _lblRatioHint.ForeColor = Color.Gray;
        _lblRatioHint.Tag = "wrap-hint";
        AddSpanRow(grid, _lblRatioHint, 0);

        // ---- 文件分档：两个阈值必须放在一起，否则用户看不到彼此的约束关系 ----
        _tierPanel.Dock = DockStyle.Fill;
        _tierPanel.BackColor = Color.White;
        _tierPanel.Margin = new Padding(0, 2, 0, 0);
        _tierPanel.Paint += DrawTierBar;
        _tierPanel.HandleCreated += (_, _) => ApplyTierPanelMinHeight();
        _tierPanel.SizeChanged += (_, _) => ApplyTierPanelMinHeight();
        ApplyTierPanelMinHeight();
        AddSpanRow(grid, _tierPanel, 0);

        _numMaxFileMb.Width = 92;
        _numMaxFileMb.Minimum = 0;
        _numMaxFileMb.Maximum = 262144;
        _numMaxFileMb.Increment = 16;
        _numMaxFileMb.Value = 64;
        _numMaxFileMb.ValueChanged += (_, _) => UpdateTierHint();

        _numRamMaxMb.Width = 92;
        _numRamMaxMb.Minimum = 0;
        _numRamMaxMb.Maximum = 262144;
        _numRamMaxMb.Increment = 16;
        _numRamMaxMb.Value = 16;
        _numRamMaxMb.ValueChanged += (_, _) => UpdateTierHint();

        AddRow(grid, "整文件缓存上限：", WithUnit(_numMaxFileMb, "MB"),
            "不超过这个大小的文件整份缓存；超过则改用大文件块缓存。0 = 不限。");
        AddRow(grid, "进内存的文件上限：", WithUnit(_numRamMaxMb, "MB"),
            "不超过这个大小的文件进内存 + SSD；介于两者之间的只进 SSD，不进内存。0 = 不进内存。");

        _lblTierHint.AutoSize = true;
        _lblTierHint.ForeColor = Color.Gray;
        _lblTierHint.Tag = "wrap-hint";
        AddSpanRow(grid, _lblTierHint, 0);
        UpdateGridHintWidths(grid);

        _numBlockKb.Width = 92;
        _numBlockKb.Minimum = 64;
        _numBlockKb.Maximum = 8192;
        _numBlockKb.Increment = 64;
        _numBlockKb.Value = 1024;
        _numBlockKb.ValueChanged += (_, _) => UpdateTierHint();
        AddRow(grid, "大文件块大小：", WithUnit(_numBlockKb, "KB"),
            "超过整文件缓存上限的文件按这个粒度分块缓存。改动后旧块缓存会失效。");

        _numPromoteHits.Width = 92;
        _numPromoteHits.Minimum = 0;
        _numPromoteHits.Maximum = 100;
        _numPromoteHits.Increment = 1;
        _numPromoteHits.Value = 3;
        AddRow(grid, "热块进内存阈值：", WithUnit(_numPromoteHits, "次"),
            "同一个块在 SSD 上被命中这么多次后复制进内存。0 = 热块不进内存。");

        _numBackendConcurrency.Width = 92;
        _numBackendConcurrency.Minimum = 1;
        _numBackendConcurrency.Maximum = 32;
        _numBackendConcurrency.Increment = 1;
        _numBackendConcurrency.Value = 4;
        AddRow(grid, "后端并发回源：", FlowRow(_numBackendConcurrency),
            "越大从后端拉取越快，但后端压力也越高。网络后端建议 2–4。");

        _chkPrefetch.Text = "后台补全小文件缓存";
        _chkPrefetch.AutoSize = true;
        var advice = NewLabel("强烈建议保持开启", Color.FromArgb(0, 102, 204));
        advice.Font = new Font(Font, FontStyle.Bold);
        AddRow(grid, "小文件填充：", FlowRow(_chkPrefetch, advice),
            "开启后首次打开即后台缓存整份文件；关闭后只有读到哪缓存到哪，小文件缓存基本失效。");

        page.Controls.Add(grid);

        _rdoSsdOnly.CheckedChanged += (_, _) => OnCacheModeChanged();
        _rdoRamSsd.CheckedChanged += (_, _) => OnCacheModeChanged();
        _numSsdGb.ValueChanged += (_, _) => UpdateRatioHint();
        _numRamMb.ValueChanged += (_, _) => UpdateRatioHint();

        return page;
    }

    private void OnCacheModeChanged()
    {
        _numRamMb.Enabled = _rdoRamSsd.Checked;
        UpdateRatioHint();
        UpdateTierHint();
    }

    /// <summary>按内存/SSD 上限给出容量比例提示（建议 SSD ≥ 内存 × 5）。</summary>
    private void UpdateRatioHint()
    {
        if (!_rdoRamSsd.Checked)
        {
            _lblRatioHint.Text = "提示：只用 SSD 时建议不低于 5GB。";
            _lblRatioHint.ForeColor = Color.Gray;
            return;
        }

        var ramMb = (double)_numRamMb.Value;
        var ssdMb = (double)_numSsdGb.Value * 1024d;
        if (ramMb <= 0)
        {
            _lblRatioHint.Text = "提示：内存上限为 0，实际只使用 SSD。";
            _lblRatioHint.ForeColor = Color.Gray;
            return;
        }

        var ratio = ssdMb / ramMb;
        if (ratio < 5)
        {
            _lblRatioHint.Text = $"提示：建议 SSD ≥ 内存 × 5（当前约 1:{ratio:0.#}）。";
            _lblRatioHint.ForeColor = Color.FromArgb(196, 96, 0);
        }
        else
        {
            _lblRatioHint.Text = $"提示：内存 : SSD ≈ 1:{ratio:0.#}，比例合理（建议 ≥ 1:5）。";
            _lblRatioHint.ForeColor = Color.Gray;
        }
    }

    /// <summary>把两个阈值的关系说成人话；两者相等时明确警告中间档不存在。</summary>
    private void UpdateTierHint()
    {
        var ram = (int)_numRamMaxMb.Value;
        var file = (int)_numMaxFileMb.Value;

        string text;
        var warn = false;

        if (ram <= 0 && file <= 0)
        {
            text = "所有文件都整份缓存进 SSD，不进内存，也不做块缓存。";
        }
        else if (ram <= 0)
        {
            text = $"≤ {file}MB 的文件整份进 SSD（不进内存）；更大的文件改用大文件块缓存。";
        }
        else if (file <= 0)
        {
            text = $"≤ {ram}MB 的文件进内存 + SSD；更大的文件整份进 SSD，不进内存。";
        }
        else if (file <= ram)
        {
            text = $"注意：进内存上限（{ram}MB）不小于整文件缓存上限（{file}MB），「只进 SSD」这一档不存在。";
            warn = true;
        }
        else
        {
            text = $"≤ {ram}MB 进内存 + SSD　·　{ram}–{file}MB 只进 SSD　·　> {file}MB 走大文件块缓存";
        }

        _lblTierHint.Text = text;
        _lblTierHint.ForeColor = warn ? Color.FromArgb(196, 96, 0) : Color.Gray;
        _tierPanel.Invalidate();
    }

    /// <summary>文件分档可视化：横轴按对数刻度（1MB–10GB），让默认值也看得见。</summary>
    private float TierDpiScale => (_tierPanel.IsHandleCreated ? _tierPanel.DeviceDpi : DeviceDpi) / 96f;

    private void ApplyTierPanelMinHeight()
    {
        if (_tierPanel.IsDisposed || !_tierPanel.IsHandleCreated) return;
        using var g = _tierPanel.CreateGraphics();
        using var font = new Font("Microsoft YaHei UI", 8F);
        var width = _tierPanel.Width > 80 ? _tierPanel.Width : ScaleLogical(700);
        var geom = ComputeTierGeometry(g, font, width, out _);
        var minH = (int)Math.Ceiling(geom.LegendBottom + geom.S * 8);
        if (Math.Abs(_tierPanel.MinimumSize.Height - minH) > 1)
            _tierPanel.MinimumSize = new Size(0, minH);
        _tierPanel.Invalidate();
    }

    private static (float Left, float Right, float BarTop, float BarHeight, float TicksTextY, float LegendY, float LegendBottom, float S)
        ComputeTierGeometry(Graphics g, Font font, int panelWidth, out float labelH)
    {
        var s = Math.Max(1f, g.DpiY / 96f);
        float S(float px) => Math.Max(1f, (float)Math.Round(px * s));
        labelH = g.MeasureString("国Ag100%", font).Height;

        var left = S(10f);
        var right = Math.Max(left + S(60f), panelWidth - S(14f));
        var barTop = labelH + S(8f);
        var barHeight = S(20f);
        var ticksTextY = barTop + barHeight + S(7f);
        var legendY = ticksTextY + labelH + S(8f);
        var legendRowH = Math.Max(S(11f), labelH) + S(4f);

        // 图例按实测宽度依次排布，不够放时自动换行
        var swatch = S(10f);
        var lx = left;
        var ly = legendY;
        foreach (var text in new[] { "内存 + SSD", "只进 SSD", "大文件块缓存" })
        {
            var tw = g.MeasureString(text, font).Width;
            var itemW = swatch + S(5f) + tw + S(18f);
            if (lx > left && lx + itemW > right)
            {
                lx = left;
                ly += legendRowH;
            }
            lx += itemW;
        }
        var legendBottom = ly + Math.Max(S(11f), labelH);
        return (left, right, barTop, barHeight, ticksTextY, legendY, legendBottom, s);
    }

    private void DrawTierBar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        var back = _tierPanel.BackColor;
        g.Clear(back == Color.Transparent ? Color.White : back);

        using var font = new Font("Microsoft YaHei UI", 8F);
        var geom = ComputeTierGeometry(g, font, _tierPanel.Width, out var labelH);
        float S(float px) => Math.Max(1f, (float)Math.Round(px * geom.S));
        var left = geom.Left;
        var right = geom.Right;
        var width = right - left;
        var barTop = geom.BarTop;
        var barHeight = geom.BarHeight;

        const double maxLog = 4.0103d; // 10240MB ≈ 10GB
        float X(double mb) => left + (float)(Math.Log10(Math.Max(mb, 1d)) / maxLog * width);

        var ramMb = (double)_numRamMaxMb.Value;
        var fileMb = (double)_numMaxFileMb.Value;
        var fileUnbounded = fileMb <= 0;

        var x0 = left;
        var x1 = ramMb > 0 ? X(ramMb) : left;
        var x2 = fileUnbounded ? right : X(fileMb);
        x1 = Math.Clamp(x1, left, right);
        x2 = Math.Clamp(x2, x1, right);

        using var ramBrush = new SolidBrush(Color.FromArgb(76, 175, 80));
        using var ssdBrush = new SolidBrush(Color.FromArgb(33, 150, 243));
        using var chunkBrush = new SolidBrush(Color.FromArgb(176, 176, 176));
        using var borderPen = new Pen(Color.FromArgb(198, 198, 198));
        using var whitePen = new Pen(Color.White, Math.Max(1.2F, 1.6F * geom.S));
        using var textBrush = new SolidBrush(Color.FromArgb(72, 72, 72));

        if (x1 > x0) g.FillRectangle(ramBrush, x0, barTop, x1 - x0, barHeight);
        if (x2 > x1) g.FillRectangle(ssdBrush, x1, barTop, x2 - x1, barHeight);
        if (right > x2) g.FillRectangle(chunkBrush, x2, barTop, right - x2, barHeight);
        g.DrawRectangle(borderPen, left, barTop, width, barHeight);

        var ticks = new (double Mb, string Text)[]
        {
            (1, "1MB"), (10, "10MB"), (100, "100MB"), (1024, "1GB"), (10240, "10GB"),
        };
        foreach (var (mb, label) in ticks)
        {
            var x = X(mb);
            g.DrawLine(borderPen, x, barTop + barHeight, x, barTop + barHeight + S(3f));
            var size = g.MeasureString(label, font);
            var tx = Math.Clamp(x - size.Width / 2F, left, Math.Max(left, right - size.Width));
            g.DrawString(label, font, textBrush, tx, geom.TicksTextY);
        }

        var markerTextY = barTop - labelH - S(4f);
        DrawTierMarker(g, x1, ramMb > 0 ? $"{ramMb:0}MB" : null, left, right, barTop, barHeight, markerTextY, whitePen, font, textBrush);
        DrawTierMarker(g, x2, fileUnbounded ? null : $"{fileMb:0}MB", left, right, barTop, barHeight, markerTextY, whitePen, font, textBrush);

        // 图例：按实测文本宽度递增 X，窄宽度自动换行，永不互相重叠
        var swatch = S(10f);
        var legendRowH = Math.Max(swatch, labelH) + S(4f);
        var lx = left;
        var ly = geom.LegendY;
        foreach (var (text, brush) in new[]
        {
            ("内存 + SSD", ramBrush), ("只进 SSD", ssdBrush), ("大文件块缓存", chunkBrush),
        })
        {
            var tw = g.MeasureString(text, font).Width;
            var itemW = swatch + S(5f) + tw + S(18f);
            if (lx > left && lx + itemW > right)
            {
                lx = left;
                ly += legendRowH;
            }
            DrawLegend(g, lx, ly, brush, text, font, textBrush, swatch, S(5f), labelH);
            lx += itemW;
        }
    }

    private static void DrawTierMarker(Graphics g, float x, string? text, float left, float right,
        float barTop, float barHeight, float textY, Pen pen, Font font, Brush brush)
    {
        if (text == null || x <= left + 1 || x >= right - 1) return;

        g.DrawLine(pen, x, barTop, x, barTop + barHeight);
        var size = g.MeasureString(text, font);
        var tx = Math.Clamp(x - size.Width / 2F, left, Math.Max(left, right - size.Width));
        g.DrawString(text, font, brush, tx, textY);
    }

    private static void DrawLegend(Graphics g, float x, float y, Brush fill, string text, Font font, Brush brush,
        float swatchSize, float gap, float textHeight)
    {
        var sy = y + Math.Max(0, (textHeight - swatchSize) / 2F);
        g.FillRectangle(fill, x, sy, swatchSize, swatchSize);
        g.DrawString(text, font, brush, x + swatchSize + gap, y);
    }

    // ================= Tab 三：一致性 =================

    private TabPage BuildConsistencyPage()
    {
        var page = new TabPage("一致性") { AutoScroll = true, Padding = new Padding(0) };
        var grid = CreateGrid();

        _chkValidateOnOpen.Text = "打开文件时校验后端是否已变化";
        _chkValidateOnOpen.AutoSize = true;
        AddRow(grid, "版本校验：", _chkValidateOnOpen,
            "通过文件大小与最后修改时间判断；发现变化会丢弃该文件的所有本地缓存后重新拉取。");

        _numValidateTtl.Width = 92;
        _numValidateTtl.Minimum = 0;
        _numValidateTtl.Maximum = 86400;
        _numValidateTtl.Increment = 10;
        _numValidateTtl.Value = 60;
        AddRow(grid, "校验结果复用：", WithUnit(_numValidateTtl, "秒"),
            "在这么多秒内不重复校验同一文件，降低后端元数据开销。0 = 每次都校验。");

        _chkServeStale.Text = "后端暂时不可达时继续使用已有缓存";
        _chkServeStale.AutoSize = true;
        AddRow(grid, "离线读取：", _chkServeStale,
            "只影响读取。写入在任何情况下都不会落到不可达的后端，会直接报错。");

        page.Controls.Add(grid);
        return page;
    }

    // ================= Tab 四：程序与日志 =================

    private TabPage BuildProgramPage()
    {
        var page = new TabPage("程序与日志") { AutoScroll = true, Padding = new Padding(0) };
        var grid = CreateGrid();

        _chkMinimizeTray.Text = "关闭窗口时最小化到托盘";
        _chkMinimizeTray.AutoSize = true;
        _chkAutoStart.Text = "开机自启（登录后自动挂载）";
        _chkAutoStart.AutoSize = true;
        _chkSuppressHints.Text = "提示类弹窗不重复提醒";
        _chkSuppressHints.AutoSize = true;
        AddRow(grid, "程序选项：", FlowRow(_chkMinimizeTray, _chkAutoStart, _chkSuppressHints),
            "只对「可以做、但提醒一下」的提示生效（如预热时选到虚拟盘外）；会拒绝的校验仍然每次弹窗。");

        _cboLogLevel.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboLogLevel.Items.AddRange(new object[] { "Debug", "Info", "Warn", "Error" });
        _cboLogLevel.Width = 140;
        _cboLogLevel.SelectedIndex = 1;
        AddRow(grid, "日志级别：", FlowRow(_cboLogLevel),
            "Debug 会记录每个文件的缓存决策，排查问题时才需要打开。");

        _txtLogFile.Width = 360;
        var btnBrowseLog = new Button { Text = "浏览...", Size = new Size(64, 27) };
        btnBrowseLog.Click += (_, _) => BrowseLogFile();
        AddRow(grid, "日志文件：", FlowRow(_txtLogFile, btnBrowseLog),
            "留空则写入缓存目录下的 logs\\nascache.log。");

        _numStatsInterval.Width = 92;
        _numStatsInterval.Minimum = 1;
        _numStatsInterval.Maximum = 3600;
        _numStatsInterval.Increment = 1;
        _numStatsInterval.Value = 10;
        AddRow(grid, "统计刷新：", WithUnit(_numStatsInterval, "秒"),
            "统计信息落盘与 CLI 控制台输出的间隔。");

        var btnImport = new Button { Text = "从 CLI 配置导入...", Size = new Size(150, 30) };
        btnImport.Click += (_, _) => ImportConfig();
        var btnExport = new Button { Text = "导出为 CLI 配置...", Size = new Size(150, 30) };
        btnExport.Click += (_, _) => ExportConfig();
        var btnOpenLog = new Button { Text = "打开日志", Size = new Size(96, 30) };
        btnOpenLog.Click += (_, _) => OpenLog();
        var btnOpenCache = new Button { Text = "打开缓存目录", Size = new Size(116, 30) };
        btnOpenCache.Click += (_, _) => OpenPath(_txtCacheDir.Text.Trim());
        var btnReset = new Button { Text = "恢复默认值", Size = new Size(110, 30) };
        btnReset.Click += (_, _) => ResetToDefaults();
        var btnPrune = new Button { Text = "清理无用缓存目录", Size = new Size(150, 30) };
        btnPrune.Click += (_, _) => PruneOrphanCacheDirectories();
        AddRow(grid, "配置管理：", FlowRow(btnImport, btnExport),
            "导入只读取缓存参数，不会改动后端列表和放置策略。");
        AddRow(grid, "工具：", FlowRow(btnOpenLog, btnOpenCache, btnPrune, btnReset),
            "「清理无用缓存目录」只删缓存根下已不属于任何后端的子目录（改过路径或删过后端后留下的），不动后端文件。");

        _chkMinimizeTray.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _prefs.MinimizeToTray = _chkMinimizeTray.Checked;
            _prefs.Save();
        };

        _chkSuppressHints.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _prefs.SuppressHints = _chkSuppressHints.Checked;
            _prefs.Save();
        };

        _chkAutoStart.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            if (!SetAutoStart(_chkAutoStart.Checked, out var error))
            {
                MessageBox.Show(this, error, "开机自启设置失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _loading = true;
                _chkAutoStart.Checked = !_chkAutoStart.Checked;
                _loading = false;
                return;
            }

            _prefs.AutoStart = _chkAutoStart.Checked;
            _prefs.Save();
            AppendLog(_chkAutoStart.Checked
                ? "已开启开机自启（计划任务 NasCacheAccel，登录后自动挂载）"
                : "已关闭开机自启");
        };

        page.Controls.Add(grid);
        return page;
    }

    private void ResetToDefaults()
    {
        if (MessageBox.Show(this, "把所有缓存与一致性参数恢复为默认值？", "恢复默认值",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _options = new CacheOptions();
        _options.MountPoint = CacheOptions.NormalizeMountPoint(_cboMount.Text);
        ApplyOptionsToControls(_options);
        AppendLog("已恢复默认值，点击“应用设置”后生效。");
    }

    private void BrowseLogFile()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "日志文件 (*.log)|*.log|所有文件|*.*",
            FileName = string.IsNullOrWhiteSpace(_txtLogFile.Text) ? "nascache.log" : _txtLogFile.Text,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _txtLogFile.Text = dialog.FileName;
    }

    private void ImportConfig()
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "JSON 配置 (*.json)|*.json|所有文件|*.*",
            FileName = "nascache.json",
            Title = "导入 CLI 配置",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var imported = CacheOptions.Load(dialog.FileName);
            imported.MountPoint = CacheOptions.NormalizeMountPoint(_cboMount.Text);
            _options = imported;
            ApplyOptionsToControls(_options);
            SaveSettings(_options);
            _pool.Cache = _options;
            SavePool();
            MarkApplied();
            AppendLog("已从 CLI 配置导入缓存参数，已保存，重新挂载后生效。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：" + ex.Message, "导入配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ExportConfig()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "JSON 配置 (*.json)|*.json|所有文件|*.*",
            FileName = "nascache.json",
            Title = "导出为 CLI 配置",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            BuildPoolCore(validateBackends: false).Cache.Save(dialog.FileName);
            MessageBox.Show(this, "已导出到：\r\n" + dialog.FileName, "导出配置",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ================= 布局小工具 =================

    private TableLayoutPanel CreateGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 0,
            Padding = new Padding(16, 12, 16, 14),
            Margin = Padding.Empty,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 186F));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        grid.SizeChanged += (_, _) => UpdateGridHintWidths(grid);
        grid.HandleCreated += (_, _) => UpdateGridHintWidths(grid);
        return grid;
    }

    private void UpdateGridHintWidths(TableLayoutPanel grid)
    {
        if (grid.IsDisposed) return;
        var maxW = Math.Max(240, grid.ClientSize.Width - grid.Padding.Horizontal - ScaleLogical(20));
        foreach (var lbl in grid.Controls.OfType<Label>().Where(l => Equals(l.Tag, "wrap-hint")))
        {
            if (Math.Abs(lbl.MaximumSize.Width - maxW) > 2)
                lbl.MaximumSize = new Size(maxW, 0);
        }
    }

    private static void AddRow(TableLayoutPanel grid, string labelText, Control control,
        string? hint = null, int height = 0)
    {
        var row = grid.RowCount;
        grid.RowCount += 1;
        // height > 0 时作为最小高度参与 AutoSize，内容（如按钮列）更高时自动撑开行高，避免固定像素裁切
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var label = NewLabel(labelText);
        label.Margin = new Padding(0, height > 0 ? 8 : 6, 8, 2);

        control.Margin = new Padding(0, 4, 8, 4);
        if (height > 0)
        {
            control.MinimumSize = new Size(0, height);
            control.Dock = DockStyle.Fill;
        }

        grid.Controls.Add(label, 0, row);
        grid.Controls.Add(control, 1, row);

        if (string.IsNullOrWhiteSpace(hint)) return;

        row = grid.RowCount;
        grid.RowCount += 1;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var hintLabel = NewLabel(hint, Color.Gray);
        hintLabel.Tag = "wrap-hint";
        hintLabel.MaximumSize = new Size(780, 0);
        hintLabel.Margin = new Padding(0, 0, 0, 8);
        grid.Controls.Add(hintLabel, 0, row);
        grid.SetColumnSpan(hintLabel, 2);
    }

    private static void AddSpanRow(TableLayoutPanel grid, Control control, int height)
    {
        var row = grid.RowCount;
        grid.RowCount += 1;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        control.Dock = DockStyle.Fill;
        control.Margin = new Padding(0, 2, 0, 2);
        if (height > 0) control.MinimumSize = new Size(0, height);
        grid.Controls.Add(control, 0, row);
        grid.SetColumnSpan(control, 2);
    }

    private static FlowLayoutPanel FlowRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 2, 0, 2),
            Padding = Padding.Empty,
        };
        foreach (var control in controls)
        {
            control.Margin = new Padding(0, 2, 8, 2);
            row.Controls.Add(control);
        }
        return row;
    }

    private static Control WithUnit(Control control, string unit) =>
        FlowRow(control, NewLabel(unit));

    private static Control WithHint(Control control, string hint) =>
        FlowRow(control, NewLabel(hint, Color.Gray));

    private static Control Spacer(int width) => new Panel
    {
        Width = width,
        Height = 1,
        Margin = Padding.Empty,
    };

    private static Label NewLabel(string text, Color? color = null)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 6, 8, 2),
        };
        if (color.HasValue) label.ForeColor = color.Value;
        return label;
    }

    // ================= 后端列表 =================

    private void RefreshBackendList()
    {
        var selected = SelectedBackend()?.Path;
        _lstBackends.BeginUpdate();
        try
        {
            _lstBackends.Items.Clear();
            foreach (var backend in _pool.Backends)
            {
                var runtime = _router?.Backends.FirstOrDefault(b =>
                    string.Equals(b.Id, backend.Id, StringComparison.OrdinalIgnoreCase));

                var item = new ListViewItem(backend.Path)
                {
                    Tag = backend,
                    ForeColor = backend.ReadOnly ? Color.FromArgb(80, 80, 80) : Color.Black,
                };
                item.SubItems.Add(KindText(backend.Kind, backend.Path));
                item.SubItems.Add(backend.ReadOnly ? "只读" : "读写");
                item.SubItems.Add(SpaceText(backend, runtime));
                _lstBackends.Items.Add(item);
            }
        }
        finally
        {
            _lstBackends.EndUpdate();
            ApplyDpiStretchColumn(_lstBackends);
            ScheduleStretchColumn(_lstBackends);
        }

        if (selected != null)
        {
            foreach (ListViewItem item in _lstBackends.Items)
            {
                if (item.Tag is BackendOptions backend &&
                    string.Equals(backend.Path, selected, StringComparison.OrdinalIgnoreCase))
                {
                    item.Selected = true;
                    break;
                }
            }
        }
    }

    private static string KindText(BackendKind kind, string path) => kind switch
    {
        BackendKind.Network => "网络共享",
        BackendKind.Usb => "移动硬盘",
        _ => "本地磁盘",
    };

    private string SpaceText(BackendOptions backend, BackendRuntime? runtime)
    {
        if (runtime is { TotalBytes: > 0 })
            return $"{CacheStatsSnapshot.FormatSize(runtime.FreeBytes)} / {CacheStatsSnapshot.FormatSize(runtime.TotalBytes)}" +
                   (!runtime.Online ? "（离线）" : runtime.ProbeTimedOut ? "（响应超时）" : string.Empty);

        try
        {
            var (free, total) = PoolRouter.VolumeInfo.Query(backend.Path);
            return total > 0
                ? $"{CacheStatsSnapshot.FormatSize(free)} / {CacheStatsSnapshot.FormatSize(total)}"
                : "-";
        }
        catch
        {
            return "-";
        }
    }

    private BackendOptions? SelectedBackend() =>
        _lstBackends.SelectedItems.Count > 0 ? _lstBackends.SelectedItems[0].Tag as BackendOptions : null;

    private void AddBackendInteractive()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择后端目录：本地磁盘、移动硬盘或网络共享均可",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        AddBackend(dialog.SelectedPath);
    }

    private void AddBackendFromText()
    {
        var text = _txtBackendInput.Text.Trim();
        if (text.Length == 0) return;
        AddBackend(text);
    }

    private void AddBackend(string rawPath)
    {
        var path = ResolveBackendPath(rawPath);
        if (path.Length == 0) return;

        var validation = PathValidator.ValidateBackend(path, SafeValidationPool(), ToolDirectory);
        if (!validation.Ok)
        {
            MessageBox.Show(this, validation.Message ?? "路径不可用。", "无法添加后端",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // 同一路径只能加一次：后端 Id 由路径派生，重复添加会得到相同的 Id。
        if (_pool.Backends.Any(b => string.Equals(PathValidator.Normalize(b.Path), path, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "这个路径已经在后端列表里了。", "无法添加后端",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var kind = BackendClassifier.Detect(path);
        var backend = new BackendOptions
        {
            Path = path,
            Kind = kind,
            ReadOnly = kind is BackendKind.Network or BackendKind.Usb,
        };

        _pool.Backends.Add(backend);
        _pool.Normalize();
        SavePool();
        RefreshBackendList();
        UpdateButtons();
        _txtBackendInput.Clear();
        AppendLog($"已添加后端：{backend.Path}（{KindText(kind, path)}，{(backend.ReadOnly ? "只读" : "读写")}）");
    }

    private void RemoveSelectedBackend()
    {
        var backend = SelectedBackend();
        if (backend == null) return;

        if (_router != null)
        {
            MessageBox.Show(this, "请先卸载虚拟盘，再修改后端列表。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _pool.Backends.RemoveAll(b => ReferenceEquals(b, backend) ||
                                     string.Equals(b.Path, backend.Path, StringComparison.OrdinalIgnoreCase));
        _pool.Normalize();
        SavePool();
        RefreshBackendList();
        UpdateButtons();
        AppendLog("已移除后端：" + backend.Path);
    }

    private void MoveSelected(int delta)
    {
        var backend = SelectedBackend();
        if (backend == null) return;

        var index = _pool.Backends.IndexOf(backend);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _pool.Backends.Count) return;

        _pool.Backends.RemoveAt(index);
        _pool.Backends.Insert(target, backend);
        RefreshBackendList();
        SavePool();
    }

    private void ToggleSelectedReadOnly()
    {
        var backend = SelectedBackend();
        if (backend == null) return;

        if (backend.ReadOnly)
        {
            if (!ConfirmVolatileWrite(backend)) return;
            backend.ReadOnly = false;
            if (backend.IsVolatile) backend.AcknowledgeRisk(DateTime.UtcNow);
            AppendLog($"后端已切换为读写：{backend.Path}");
        }
        else
        {
            backend.ReadOnly = true;
            AppendLog($"后端已切换为只读：{backend.Path}");
        }

        SavePool();
        RefreshBackendList();
        UpdateButtons();
    }

    /// <summary>易失性后端启用读写前的警示确认。只读同样能加速，把用户劝回只读是最好结果。</summary>
    private bool ConfirmVolatileWrite(BackendOptions backend)
    {
        if (!backend.IsVolatile) return true;
        if (backend.RiskAcknowledged) return true;

        var kindName = backend.Kind == BackendKind.Network ? "网络共享" : "USB 移动硬盘";
        var detail = backend.Kind == BackendKind.Network
            ? "网络抖动、服务端重启或断线时，写入会直接失败，已写入的部分可能不完整。"
            : "使用中拔出、供电不足或设备掉线时，写入会直接失败，已写入的部分可能不完整。";

        var message =
            $"即将为{kindName}启用读写模式：\n\n" +
            "• 写入直接落到后端，不经过本地缓存暂存，也不会自动重试。\n" +
            $"• {detail}\n" +
            "• 因上述原因导致的数据丢失或文件损坏，本工具不承担责任。\n\n" +
            "只读模式同样能获得完整的读取加速，并且没有写入风险。\n\n" +
            "确定要启用读写吗？";

        var result = MessageBox.Show(this, message, "启用读写模式",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        return result == DialogResult.Yes;
    }

    // ================= 设置存取 =================

    private static string ToolDirectory => AppContext.BaseDirectory.TrimEnd('\\');

    private PoolOptions CurrentPoolForValidation() => BuildPoolCore(validateBackends: false);

    /// <summary>构造一个只用于路径校验的上下文；缓存目录无效时退回默认值，避免校验本身抛异常。</summary>
    private PoolOptions SafeValidationPool()
    {
        try
        {
            return CurrentPoolForValidation();
        }
        catch
        {
            var fallback = Clone(_options);
            fallback.MountPoint = CacheOptions.NormalizeMountPoint(_cboMount.Text);
            fallback.Normalize();
            return new PoolOptions
            {
                MountPoint = fallback.MountPoint,
                Cache = fallback,
                Backends = _pool.Backends.Select(b => b.Clone()).ToList(),
            };
        }
    }

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            try
            {
                _options = File.Exists(ConfigPath) ? CacheOptions.Load(ConfigPath) : new CacheOptions();
            }
            catch
            {
                _options = new CacheOptions();
            }

            try
            {
                if (File.Exists(PoolConfigPath))
                {
                    _pool = PoolOptions.Load(PoolConfigPath);
                }
                else if (!string.IsNullOrWhiteSpace(_options.BackendPath))
                {
                    _pool = PoolOptions.FromLegacy(_options);
                }
                else
                {
                    _pool = new PoolOptions();
                }
            }
            catch
            {
                _pool = new PoolOptions();
            }

            _pool.Cache = _options;
            _pool.Normalize();

            ApplyOptionsToControls(_options);
            _numReserveGb.Value = _pool.ReserveBytes is { } reserve
                ? Clamp(reserve / 1024m / 1024m / 1024m, _numReserveGb.Minimum, _numReserveGb.Maximum)
                : 0m;
            RefreshBackendList();
        }
        finally
        {
            _loading = false;
        }

        _chkMinimizeTray.Checked = _prefs.MinimizeToTray;
        _chkSuppressHints.Checked = _prefs.SuppressHints;
        _chkAutoStart.Checked = IsAutoStartEnabled();
        _prefs.AutoStart = _chkAutoStart.Checked;
    }

    private void SaveSettings(CacheOptions options)
    {
        try
        {
            options.Save(ConfigPath);
        }
        catch (Exception ex)
        {
            AppendLog($"保存配置失败：{ex.Message}");
        }
    }

    private void SavePool()
    {
        try
        {
            _pool.Save(PoolConfigPath);
        }
        catch (Exception ex)
        {
            AppendLog($"保存池配置失败：{ex.Message}");
        }
    }

    // ================= 应用设置 / 未保存更改 =================

    /// <summary>把界面上的设置收集成一份可比较的快照；参数还不合法时返回 null。</summary>
    private string? CaptureSnapshot()
    {
        try
        {
            var pool = BuildPoolCore(validateBackends: false);
            // 后端列表的增删/排序是即时保存的，不参与“未应用”判断，否则加个目录就一直显示未应用。
            pool.Backends.Clear();
            return JsonSerializer.Serialize(pool, CacheOptions.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把当前界面状态记为“已保存/已应用”，并刷新应用按钮。</summary>
    private void MarkApplied()
    {
        _appliedSnapshot = CaptureSnapshot();
        _snapshotReady = true;
        _hasPendingChanges = false;
        RefreshDirtyUi();
    }

    private void OnSettingChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        RefreshDirtyUi();
    }

    /// <summary>递归给所有设置控件挂上“改动即检查”的事件；运行日志框除外。</summary>
    private void HookDirtyTracking(Control root)
    {
        foreach (Control control in root.Controls)
        {
            if (ReferenceEquals(control, _txtLog)) continue;

            switch (control)
            {
                case NumericUpDown numeric:
                    numeric.ValueChanged += OnSettingChanged;
                    break;
                case CheckBox check:
                    check.CheckedChanged += OnSettingChanged;
                    break;
                case RadioButton radio:
                    radio.CheckedChanged += OnSettingChanged;
                    break;
                case ComboBox combo:
                    combo.SelectedIndexChanged += OnSettingChanged;
                    combo.TextChanged += OnSettingChanged;
                    break;
                case TextBox text:
                    text.TextChanged += OnSettingChanged;
                    break;
            }

            if (control.HasChildren) HookDirtyTracking(control);
        }
    }

    private void RefreshDirtyUi()
    {
        if (_loading || _closing || !_snapshotReady) return;

        var current = CaptureSnapshot();
        _hasPendingChanges = current == null || !string.Equals(current, _appliedSnapshot, StringComparison.Ordinal);

        _btnApply.Enabled = _hasPendingChanges && !_cacheSwitchBusy;
        if (_fontBold != null) _btnApply.Font = _hasPendingChanges ? _fontBold : Font;
        _lblDirty.Text = _hasPendingChanges ? "● 有未应用的更改" : "设置已应用";
        _lblDirty.ForeColor = _hasPendingChanges
            ? Color.FromArgb(198, 88, 0)
            : Color.FromArgb(110, 110, 110);
        Text = _hasPendingChanges ? _titleBase + " *" : _titleBase;
    }

    /// <summary>点“应用设置”：校验 → 落盘 → 若已挂载则询问是否立刻重新挂载。</summary>
    private bool ApplyChanges()
    {
        if (_cacheSwitchBusy) return false;
        var pool = BuildPool(out var error);
        if (pool == null)
        {
            MessageBox.Show(this, error ?? "设置不完整，无法应用。", "无法应用设置",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        _pool = pool;
        _options = pool.Cache;
        SaveSettings(pool.Cache);
        SavePool();
        RefreshBackendList();
        MarkApplied();
        UpdateStatus();
        AppendLog("设置已保存。");

        if (_instance == null)
        {
            AppendLog("虚拟盘尚未挂载，点击“挂载”后生效。");
            return true;
        }

        var remount = MessageBox.Show(this,
            "设置已保存，但需要重新挂载虚拟盘才会生效。\r\n\r\n现在立即重新挂载吗？\r\n" +
            "（正在读写虚拟盘的程序可能短暂读取失败）",
            "应用设置", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (remount == DialogResult.Yes)
        {
            MountOrRemount(confirmed: true);
        }
        else
        {
            AppendLog("设置已保存，等待重新挂载后生效。");
        }

        return true;
    }

    private void ApplyOptionsToControls(CacheOptions options)
    {
        _loading = true;
        try
        {
            FillMountLetters(options.MountPoint);
            _txtCacheDir.Text = options.CacheDirectory;
            _numSsdGb.Value = Clamp((decimal)options.SsdCacheSizeGb, _numSsdGb.Minimum, _numSsdGb.Maximum);
            _numRamMb.Value = Clamp(options.RamCacheSizeMb, (int)_numRamMb.Minimum, (int)_numRamMb.Maximum);
            _rdoRamSsd.Checked = options.RamCacheEnabled;
            _rdoSsdOnly.Checked = !options.RamCacheEnabled;
            _numRamMb.Enabled = options.RamCacheEnabled;

            _numMaxFileMb.Value = Clamp((decimal)options.MaxCacheFileSizeMb,
                _numMaxFileMb.Minimum, _numMaxFileMb.Maximum);
            _numRamMaxMb.Value = Clamp(options.RamMaxFileSizeMb,
                (int)_numRamMaxMb.Minimum, (int)_numRamMaxMb.Maximum);
            _numBlockKb.Value = Clamp(options.BlockSizeKb, (int)_numBlockKb.Minimum, (int)_numBlockKb.Maximum);
            _numPromoteHits.Value = Clamp(options.RamChunkPromoteHits,
                (int)_numPromoteHits.Minimum, (int)_numPromoteHits.Maximum);
            _numBackendConcurrency.Value = Clamp(options.BackendReadConcurrency,
                (int)_numBackendConcurrency.Minimum, (int)_numBackendConcurrency.Maximum);
            _chkPrefetch.Checked = options.PrefetchOnOpen;

            _chkValidateOnOpen.Checked = options.ValidateOnOpen;
            _numValidateTtl.Value = Clamp(options.ValidateTtlSeconds,
                (int)_numValidateTtl.Minimum, (int)_numValidateTtl.Maximum);
            _chkServeStale.Checked = options.ServeStaleWhenBackendUnavailable;

            var level = string.IsNullOrWhiteSpace(options.LogLevel) ? "Info" : options.LogLevel;
            var levelIndex = _cboLogLevel.Items.IndexOf(level);
            _cboLogLevel.SelectedIndex = levelIndex >= 0 ? levelIndex : 1;
            _txtLogFile.Text = options.LogFile ?? string.Empty;
            _numStatsInterval.Value = Clamp(options.StatsIntervalSeconds,
                (int)_numStatsInterval.Minimum, (int)_numStatsInterval.Maximum);

            _cboPlacement.SelectedIndex = _pool.Placement == PlacementPolicy.MostFree ? 1 : 0;
            _chkProfileEnabled.Checked = options.Profile.Enabled;
            RefreshProfileTargetsList();

            UpdateRatioHint();
            UpdateTierHint();
        }
        finally
        {
            _loading = false;
        }

        RefreshDirtyUi();
    }

    private static CacheOptions Clone(CacheOptions source)
    {
        var json = JsonSerializer.Serialize(source, CacheOptions.JsonOptions);
        return JsonSerializer.Deserialize<CacheOptions>(json, CacheOptions.JsonOptions) ?? new CacheOptions();
    }

    private static decimal Clamp(decimal value, decimal min, decimal max) =>
        value < min ? min : value > max ? max : value;

    private static int Clamp(int value, int min, int max) =>
        value < min ? min : value > max ? max : value;

    private void FillMountLetters(string? current)
    {
        _cboMount.Items.Clear();
        for (var c = 'E'; c <= 'Z'; c++)
        {
            var letter = c + ":";
            if (!Directory.Exists(letter + "\\")) _cboMount.Items.Add(letter);
        }

        var normalized = CacheOptions.NormalizeMountPoint(current);
        if (!_cboMount.Items.Contains(normalized)) _cboMount.Items.Add(normalized);
        _cboMount.Text = normalized;
    }

    private static string ResolveBackendPath(string? input)
    {
        var text = (input ?? string.Empty).Trim().Trim('"');
        if (text.Length == 0) return string.Empty;
        return PathValidator.Normalize(text);
    }

    /// <summary>把界面上的设置收集成池配置；validateBackends 为 false 时只做结构组装。</summary>
    private PoolOptions BuildPoolCore(bool validateBackends)
    {
        var options = Clone(_options);
        options.MountPoint = CacheOptions.NormalizeMountPoint(_cboMount.Text);
        options.CacheDirectory = Path.GetFullPath(_txtCacheDir.Text.Trim().Length == 0
            ? Path.Combine(DataDirectory, "cache")
            : _txtCacheDir.Text.Trim());

        options.SsdCacheSizeGb = (double)_numSsdGb.Value;
        options.RamCacheEnabled = _rdoRamSsd.Checked;
        options.RamCacheSizeMb = _rdoRamSsd.Checked ? (int)_numRamMb.Value : 0;

        options.MaxCacheFileSizeMb = (double)_numMaxFileMb.Value;
        options.RamMaxFileSizeMb = (int)_numRamMaxMb.Value;
        options.BlockSizeKb = (int)_numBlockKb.Value;
        options.RamChunkPromoteHits = (int)_numPromoteHits.Value;
        options.BackendReadConcurrency = (int)_numBackendConcurrency.Value;
        options.PrefetchOnOpen = _chkPrefetch.Checked;

        options.ValidateOnOpen = _chkValidateOnOpen.Checked;
        options.ValidateTtlSeconds = (int)_numValidateTtl.Value;
        options.ServeStaleWhenBackendUnavailable = _chkServeStale.Checked;

        options.LogLevel = _cboLogLevel.Text;
        options.LogFile = string.IsNullOrWhiteSpace(_txtLogFile.Text) ? null : _txtLogFile.Text.Trim();
        options.StatsIntervalSeconds = (int)_numStatsInterval.Value;
        options.Profile.Enabled = _chkProfileEnabled.Checked;
        options.Normalize();

        var pool = new PoolOptions
        {
            MountPoint = options.MountPoint,
            Cache = options,
            Placement = _cboPlacement.SelectedIndex == 1 ? PlacementPolicy.MostFree : PlacementPolicy.Sequential,
            ReserveBytes = _numReserveGb.Value > 0
                ? (long)(_numReserveGb.Value * 1024m * 1024m * 1024m)
                : null,
            Backends = _pool.Backends.Select(b => b.Clone()).ToList(),
        };
        pool.Normalize();
        return pool;
    }

    private PoolOptions? BuildPool(out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(_txtCacheDir.Text))
        {
            error = "请选择本地 SSD 缓存目录。";
            return null;
        }

        PoolOptions pool;
        try
        {
            pool = BuildPoolCore(validateBackends: false);
        }
        catch (Exception ex)
        {
            error = "缓存目录无效：" + ex.Message;
            return null;
        }

        var cacheRoot = Path.GetPathRoot(pool.CacheRoot);
        if (string.IsNullOrEmpty(cacheRoot) || cacheRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            error = "缓存目录必须是本地磁盘路径，例如 D:\\NasCache。";
            return null;
        }

        try
        {
            if (new DriveInfo(cacheRoot).DriveType == DriveType.Network)
            {
                error = "缓存目录不能放在网络盘上，否则起不到加速作用。";
                return null;
            }
        }
        catch
        {
            // 无法判断就交给后续创建失败提示
        }

        if (pool.Backends.Count == 0)
        {
            error = "请至少添加一个后端目录。";
            return null;
        }

        if (Directory.Exists(pool.MountPoint + "\\"))
        {
            error = $"盘符 {pool.MountPoint} 已被占用，请换一个。";
            return null;
        }

        foreach (var backend in pool.Backends)
        {
            // 校验时要把自己排除掉，否则会被「与已添加后端重合」误判。
            var context = new PoolOptions
            {
                MountPoint = pool.MountPoint,
                Cache = pool.Cache,
                MetadataRoot = pool.MetadataRoot,
                Backends = pool.Backends.Where(b => !ReferenceEquals(b, backend)).ToList(),
            };

            var validation = PathValidator.ValidateBackend(backend.Path, context, ToolDirectory);
            if (!validation.Ok)
            {
                error = validation.Message;
                return null;
            }

            if (!Directory.Exists(backend.Path))
            {
                error = $"无法访问后端目录：{backend.Path}\r\n请确认目录存在；网络共享还需确认可访问。";
                return null;
            }

            if (!backend.ReadOnly && backend.IsVolatile && !ConfirmVolatileWrite(backend))
            {
                error = $"已取消：{backend.Path} 未确认读写风险。";
                return null;
            }
        }

        return pool;
    }

    // ================= 挂载 / 卸载 =================

    private bool MountOrRemount(bool silent = false, bool confirmed = false,
        PoolOptions? overridePool = null, bool persistSettings = true)
    {
        if (_cacheSwitchBusy && overridePool == null) return false;

        if (_instance != null)
        {
            if (!silent && !confirmed)
            {
                var result = MessageBox.Show(this,
                    "修改设置需要重新挂载虚拟盘。\r\n正在运行的程序可能读取失败，确定继续吗？",
                    "重新挂载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (result != DialogResult.Yes) return false;
            }

            Unmount();
        }

        PoolOptions? pool = overridePool;
        string? error = null;
        if (pool == null) pool = BuildPool(out error);
        if (pool == null)
        {
            if (silent) AppendLog("自动挂载失败：" + (error ?? "参数有误"));
            else MessageBox.Show(this, error ?? "参数有误", "无法挂载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        PoolRouter? router = null;
        Log? log = null;
        Dokan? dokan = null;
        DokanInstance? instance = null;
        try
        {
            Directory.CreateDirectory(pool.CacheRoot);
            log = new Log(pool.Cache.EffectiveLogFile, Log.ParseLevel(pool.Cache.LogLevel), false);
            router = new PoolRouter(pool, log);
            router.Initialize();
            router.BackendStateChanged += change => SafeInvoke(() =>
                AppendLog(change.Online
                    ? $"后端已恢复：{change.BackendId}"
                    : $"后端离线：{change.BackendId}，请检查存储设备状态。"));

            var fileSystem = new AggregateFileSystem(router, log);
            dokan = new Dokan(new GuiDokanLogger(log));
            instance = new DokanInstanceBuilder(dokan)
                .ConfigureOptions(o =>
                {
                    o.Options = DokanOptions.FixedDrive;
                    o.MountPoint = pool.MountPoint + "\\";
                    o.TimeOut = TimeSpan.FromSeconds(30);
                    o.SingleThread = false;
                })
                .Build(fileSystem);

            _router = router;
            _log = log;
            _dokan = dokan;
            _instance = instance;
            _fileSystem = fileSystem;
            _activePool = pool;
            _hitHistory.Clear();

            if (persistSettings)
            {
                _pool = pool;
                _options = pool.Cache;
                SaveSettings(pool.Cache);
                SavePool();
                MarkApplied();
            }
            RefreshBackendList();
            UpdateButtons();

            StartIndexFill(router);
            UpdateStatus();

            AppendLog($"已挂载 {pool.MountPoint}\\ → {string.Join(" + ", pool.Backends.Select(b => b.Path))}");
            AppendLog($"策略 {PlacementText(pool.Placement)}；缓存目录 {pool.CacheRoot}；" +
                      $"SSD 上限 {pool.Cache.SsdCacheSizeGb:0.#} GB；" +
                      (pool.Cache.RamCacheEnabled ? $"RAM 上限 {pool.Cache.RamCacheSizeMb} MB" : "仅使用 SSD 缓存"));
            return true;
        }
        catch (Exception ex)
        {
            try { instance?.Dispose(); } catch { /* ignore */ }
            try { dokan?.Dispose(); } catch { /* ignore */ }
            try { router?.Dispose(); } catch { /* ignore */ }
            try { log?.Dispose(); } catch { /* ignore */ }

            var hint = ex is DllNotFoundException
                ? "未找到 Dokan 驱动，请先安装 Dokan 2.3.1.1000 驱动（需要管理员权限）。"
                : "请确认盘符未被占用、后端目录可访问，并查看日志。";
            if (silent)
            {
                AppendLog($"自动挂载失败：{ex.Message}（{hint}）");
                _tray?.ShowBalloonTip(4000, "NasCache 自动挂载失败", ex.Message, ToolTipIcon.Warning);
            }
            else
            {
                MessageBox.Show(this, $"挂载失败：{ex.Message}\r\n\r\n{hint}", "挂载失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            return false;
        }
    }

    private static string PlacementText(PlacementPolicy policy) =>
        policy == PlacementPolicy.MostFree ? "选剩余最多" : "顺序填充";

    /// <summary>
    /// 索引在后台补齐，挂载本身不等扫描；界面只显示进度，卸载时取消。
    /// 未补齐时浏览某个目录会现场枚举那一个目录，不必等全量完成。
    /// </summary>
    private void StartIndexFill(PoolRouter router)
    {
        try { _fillCts?.Cancel(); } catch { /* ignore */ }

        var cts = new CancellationTokenSource();
        _fillCts = cts;
        _fillStatus = "索引后台补齐中…";

        var progress = new Progress<FillProgress>(p =>
        {
            if (cts.IsCancellationRequested || !ReferenceEquals(_router, router)) return;
            _fillStatus = p.Completed
                ? $"索引就绪（{p.FilesKnown} 个文件）"
                : $"索引补齐中 {p.DirectoriesDone} 个目录 / {p.FilesKnown} 个文件";
            UpdateStatus();
        });

        Task.Run(() =>
        {
            try
            {
                router.FillMissing(cts.Token, progress);
            }
            catch (OperationCanceledException)
            {
                // 卸载时正常退出
            }
            catch (Exception ex)
            {
                if (cts.IsCancellationRequested) return;
                SafeInvoke(() =>
                {
                    _fillStatus = "索引补齐中断";
                    AppendLog("索引补齐中断：" + ex.Message);
                    UpdateStatus();
                });
            }
        });
    }

    private void UnmountByUser()
    {
        if (_instance == null || _cacheSwitchBusy) return;
        var result = MessageBox.Show(this, "确定卸载虚拟盘？正在运行的程序会读取失败。", "卸载",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (result != DialogResult.Yes) return;
        Unmount();
    }

    private void Unmount()
    {
        try { _profileWarmCts?.Cancel(); } catch { /* ignore */ }
        try { _fillCts?.Cancel(); } catch { /* ignore */ }
        _fillCts = null;
        _fillStatus = null;
        try { _instance?.Dispose(); } catch (Exception ex) { AppendLog("卸载异常：" + ex.Message); }
        _instance = null;

        try { _dokan?.Dispose(); } catch { /* ignore */ }
        _dokan = null;
        _fileSystem = null;

        try { _router?.Dispose(); } catch { /* ignore */ }
        _router = null;

        try { _log?.Dispose(); } catch { /* ignore */ }
        _log = null;

        _activePool = null;
        AppendLog("已卸载虚拟盘。");
        RefreshBackendList();
        UpdateButtons();
        UpdateStatus();
    }

    private void PurgeCache()
    {
        if (_cacheSwitchBusy || _profileWarming)
        {
            MessageBox.Show(this, "正在预热或切换缓存，请先点“停止预热”或等待预热完成后再清空缓存。", "清空缓存",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, "确定清空 SSD 缓存？下次读取会重新从后端目录拉取。", "清空缓存",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        try
        {
            if (_router != null)
            {
                foreach (var backend in _router.Backends) backend.Engine.Purge();
            }
            else
            {
                var pool = BuildPoolCore(validateBackends: false);
                Directory.CreateDirectory(pool.CacheRoot);
                using var log = new Log(pool.Cache.EffectiveLogFile, LogLevel.Warn, false);
                using var router = new PoolRouter(pool, log);
                router.Initialize();
                foreach (var backend in router.Backends) backend.Engine.Purge();
            }

            AppendLog("缓存已清空。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "清空缓存失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ================= 状态刷新 =================

    private sealed record PoolStats(
        long ReadOps, long ReadBytes, long CacheOps, long BackendBytes,
        long Evictions, long EvictedBytes, long CachedBytes, int CachedFiles,
        long ChunkBytes, int ChunkCount, long RamBytes, long Opens, long OpenHits, long WriteFailures)
    {
        public double HitRate => ReadOps == 0 ? 0 : (double)CacheOps / ReadOps;
        public double OpenHitRate => Opens == 0 ? 0 : (double)OpenHits / Opens;
    }

    private PoolStats? Aggregate()
    {
        if (_router == null) return null;

        long readOps = 0, readBytes = 0, cacheOps = 0, backendBytes = 0;
        long evictions = 0, evictedBytes = 0, cachedBytes = 0, chunkBytes = 0, ramBytes = 0, opens = 0, openHits = 0;
        long writeFailures = 0;
        var cachedFiles = 0;
        var chunkCount = 0;

        foreach (var backend in _router.Backends)
        {
            var stats = backend.Engine.Stats;
            readOps += stats.ReadOps;
            readBytes += stats.ReadBytes;
            cacheOps += stats.RamOps + stats.SsdOps;
            backendBytes += stats.SmbReadBytes;
            evictions += stats.Evictions;
            evictedBytes += stats.EvictedBytes;
            writeFailures += stats.WriteFailures;
            opens += stats.Opens;
            openHits += stats.OpenHits;
            cachedBytes += backend.Engine.CachedBytes;
            cachedFiles += backend.Engine.CachedFileCount;
            chunkBytes += backend.Engine.CachedChunkBytes;
            chunkCount += backend.Engine.CachedChunkCount;
            ramBytes += backend.Engine.RamCachedBytes;
        }

        return new PoolStats(readOps, readBytes, cacheOps, backendBytes, evictions, evictedBytes,
            cachedBytes, cachedFiles, chunkBytes, chunkCount, ramBytes, opens, openHits, writeFailures);
    }

    private void UpdateStatus()
    {
        var stats = Aggregate();
        if (_router == null || _activePool == null || stats == null)
        {
            _lblStatus.Text = "状态：未挂载";
            _lblHit.Text = "命中率：-";
            _lblRead.Text = "读取量：-";
            _lblNet.Text = "后端流量：-";
            _lblEvict.Text = "淘汰：-";
            _lblSsd.Text = "SSD 已用：-";
            _lblRam.Text = "RAM 已用：-";
            _lblFiles.Text = "缓存文件：-";
            _lblOpenHit.Text = "打开命中率：-";
            _lblOfflineBanner.Visible = false;
            _lblStatus.ForeColor = SystemColors.ControlText;
            _barSsd.Value = 0;
            _chart.Invalidate();
            UpdateTrayText(null);
            return;
        }

        var options = _activePool.Cache;
        var backends = _router.Backends;
        SetOfflineBanner(backends);

        var offlineCount = backends.Count(b => !b.Online);
        var timeoutCount = backends.Count(b => b.Online && b.ProbeTimedOut);
        var writeFailNote = stats.WriteFailures > 0
            ? $"｜缓存盘写入失败 {stats.WriteFailures} 次（请检查缓存盘空间）"
            : string.Empty;
        _lblStatus.Text = $"状态：已挂载 {_activePool.MountPoint}\\ → {backends.Count} 个后端" +
                          (offlineCount > 0 ? $"｜{offlineCount} 个离线" : string.Empty) +
                          (timeoutCount > 0 ? $"｜{timeoutCount} 个响应超时" : string.Empty) +
                          (_fillStatus != null ? "｜" + _fillStatus : string.Empty) +
                          (_hasPendingChanges ? "｜设置已修改，需重新挂载生效" : string.Empty) +
                          writeFailNote;
        _lblStatus.ForeColor = stats.WriteFailures > 0 ? Color.Firebrick : SystemColors.ControlText;
        _lblHit.Text = $"命中率：{stats.HitRate:P1}";
        _lblRead.Text = $"读取量：{CacheStatsSnapshot.FormatSize(stats.ReadBytes)}";
        _lblNet.Text = $"后端流量：{CacheStatsSnapshot.FormatSize(stats.BackendBytes)}";
        _lblEvict.Text = $"淘汰：{stats.Evictions} 个 / {CacheStatsSnapshot.FormatSize(stats.EvictedBytes)}";

        // 缓存按后端隔离，上限是「每个后端」各自的。统计却是各后端累加的，
        // 所以这里必须用「每后端 × 后端数」当分母，否则 3 个后端会显示成 15GB / 5GB。
        var backendCount = Math.Max(1, backends.Count);
        var totalSsdBytes = stats.CachedBytes + stats.ChunkBytes;
        var ssdLimit = _activePool.TotalSsdLimit(backendCount);
        var perBackendNote = backendCount > 1 ? $"（每后端 {CacheStatsSnapshot.FormatSize(options.SsdCacheSizeBytes)}）" : string.Empty;
        _lblSsd.Text = "SSD 已用：" + (ssdLimit == long.MaxValue || ssdLimit <= 0
            ? $"{CacheStatsSnapshot.FormatSize(totalSsdBytes)} / 不限"
            : $"{CacheStatsSnapshot.FormatSize(totalSsdBytes)} / {CacheStatsSnapshot.FormatSize(ssdLimit)}{perBackendNote}");

        var ramLimit = _activePool.TotalRamLimitBytes(backendCount);
        var ramPerBackendNote = backendCount > 1 ? $"（每后端 {options.RamCacheSizeMb} MB）" : string.Empty;
        _lblRam.Text = "RAM 已用：" + (options.RamCacheEnabled
            ? $"{CacheStatsSnapshot.FormatSize(stats.RamBytes)} / {CacheStatsSnapshot.FormatSize(ramLimit)}{ramPerBackendNote}"
            : "未启用");
        _lblFiles.Text = $"缓存文件：{stats.CachedFiles.ToString(CultureInfo.InvariantCulture)}" +
                         $"（大文件块：{stats.ChunkCount.ToString(CultureInfo.InvariantCulture)}）";
        _lblOpenHit.Text = $"打开命中率：{stats.OpenHitRate:P1}";

        if (ssdLimit == long.MaxValue || ssdLimit <= 0)
        {
            _barSsd.Value = 0;
        }
        else
        {
            _barSsd.Value = (int)Math.Clamp(totalSsdBytes * 100 / ssdLimit, 0, 100);
        }

        UpdateTrayText(stats);
    }

    /// <summary>任一行后端离线时显示横幅；配置里记着名字，用户能直接去检查那一台。</summary>
    private void SetOfflineBanner(IReadOnlyList<BackendRuntime>? backends)
    {
        if (backends == null || backends.Count == 0)
        {
            _lblOfflineBanner.Visible = false;
            return;
        }

        var offline = backends.Where(b => !b.Online).ToList();

        // 探测超时但还没判离线：这不是「确定没了」，而是「确认不了」。要单独说，
        // 否则用户只看到一切正常，实际每个读都在等网络超时。
        var timedOut = backends.Where(b => b.Online && b.ProbeTimedOut).ToList();

        if (offline.Count == 0 && timedOut.Count == 0)
        {
            _lblOfflineBanner.Visible = false;
            return;
        }

        var parts = new List<string>();
        if (offline.Count > 0)
        {
            var names = string.Join("、", offline.Select(b => b.Options.DisplayName));
            parts.Add($"后端离线（{offline.Count}/{backends.Count}）：{names} —— 这些后端上的文件暂时读不到，" +
                      "正在运行的程序可能报错；恢复后会自动继续使用。");
        }

        if (timedOut.Count > 0)
        {
            var names = string.Join("、", timedOut.Select(b => b.Options.DisplayName));
            parts.Add($"后端响应超时（{timedOut.Count}/{backends.Count}）：{names} —— 暂时确认不了它是否可用，" +
                      "这段时间访问这些后端会变慢；如果一直这样，请检查网络和存储设备。");
        }

        _lblOfflineBanner.Text = "⚠ " + string.Join("　", parts);
        _lblOfflineBanner.Visible = true;
    }

    private void OnTick()
    {
        UpdateStatus();
        if (IsProfileTabActive && ++_profileTick >= 5)
        {
            _profileTick = 0;
            try
            {
                RefreshProfileOverview();
                RunProfileQuery(silent: true);
            }
            catch { /* 画像刷新不影响主界面 */ }
        }
        var stats = Aggregate();
        if (stats != null)
        {
            _hitHistory.Add(stats.HitRate);
            if (_hitHistory.Count > 180) _hitHistory.RemoveAt(0);
        }

        if (_router != null)
        {
            for (var i = 0; i < _lstBackends.Items.Count && i < _router.Backends.Count; i++)
            {
                var backend = _router.Backends[i];
                var option = _pool.Backends.FirstOrDefault(b =>
                    string.Equals(b.Id, backend.Id, StringComparison.OrdinalIgnoreCase));
                if (option == null) continue;
                _lstBackends.Items[i].SubItems[3].Text = SpaceText(option, backend);
                _lstBackends.Items[i].SubItems[2].Text = option.ReadOnly ? "只读" : "读写";
            }
        }

        _chart.Invalidate();
    }

    private void DrawHitChart(object? sender, PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(Color.White);

        var s = Math.Max(1f, (_chart.IsHandleCreated ? _chart.DeviceDpi : DeviceDpi) / 96f);
        int S(int px) => Math.Max(1, (int)Math.Round(px * s));
        using var font = new Font("Microsoft YaHei UI", 8F);
        var labelBoxH = TextRenderer.MeasureText(graphics, "100%", font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height + S(3);
        var rightGutter = TextRenderer.MeasureText(graphics, "100%", font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + S(14);

        // 顶部留标题栏高度，右侧留 100%/0% 刻度栏宽度，避免文字画出右边界或与标题重叠
        var topBand = labelBoxH + S(5);
        var leftPad = S(10);
        var plot = new Rectangle(leftPad, topBand,
            Math.Max(10, _chart.Width - leftPad - rightGutter - S(4)),
            Math.Max(10, _chart.Height - topBand - S(10)));

        using var gridPen = new Pen(Color.FromArgb(235, 235, 235));
        using var axisPen = new Pen(Color.FromArgb(210, 210, 210));
        using var brush = new SolidBrush(Color.Gray);

        for (var i = 0; i <= 4; i++)
        {
            var y = plot.Top + plot.Height * i / 4;
            graphics.DrawLine(gridPen, plot.Left, y, plot.Right, y);
        }

        graphics.DrawRectangle(axisPen, plot);

        if (_hitHistory.Count >= 2)
        {
            var points = new PointF[_hitHistory.Count];
            for (var i = 0; i < _hitHistory.Count; i++)
            {
                var x = plot.Left + (float)plot.Width * i / (_hitHistory.Count - 1);
                var value = Math.Clamp(_hitHistory[i], 0, 1);
                points[i] = new PointF(x, plot.Bottom - (float)(value * plot.Height));
            }

            using var linePen = new Pen(Color.FromArgb(0, 120, 215), Math.Max(1.5F, 2F * s));
            graphics.DrawLines(linePen, points);
        }

        TextRenderer.DrawText(graphics, "100%", font, new Rectangle(plot.Right + S(4), plot.Top - labelBoxH / 2, rightGutter - S(4), labelBoxH),
            Color.Gray, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(graphics, "0%", font, new Rectangle(plot.Right + S(4), plot.Bottom - labelBoxH / 2, rightGutter - S(4), labelBoxH),
            Color.Gray, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(graphics, $"命中率曲线（最近 {_hitHistory.Count} 秒，每秒采样）", font,
            new Rectangle(plot.Left + S(2), S(2), plot.Width - S(4), labelBoxH), Color.Gray,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
    }

    private void UpdateTrayText(PoolStats? stats)
    {
        if (_tray == null) return;
        if (_router == null || stats == null || _activePool == null)
        {
            _tray.Text = "NasCache 未挂载";
            return;
        }

        _tray.Text = $"NasCache {_activePool.MountPoint} 命中 {stats.HitRate:P0}";
    }

    private void UpdateButtons()
    {
        var mounted = _instance != null;
        _btnMount.Text = mounted ? "重新挂载" : "挂载";
        _btnMount.Enabled = !_cacheSwitchBusy;
        _btnUnmount.Enabled = mounted && !_cacheSwitchBusy;
        _btnPurgeCache.Enabled = !_cacheSwitchBusy;

        var hasSelection = SelectedBackend() != null;
        _btnRemoveBackend.Enabled = hasSelection && !mounted;
        _btnToggleReadOnly.Enabled = hasSelection;
        UpdateProfileActionButtons();
    }

    // ================= 工具 =================

    /// <summary>
    /// 信息性提示：勾了「不重复提醒」就只写日志。
    /// 只用于「可以做、但提醒一下」的提示；会拒绝本次操作的校验不能走这里。
    /// </summary>
    private void ShowHint(string title, string message)
    {
        if (_prefs.SuppressHints)
        {
            AppendLog($"{title}：{message.Replace("\r\n", " ")}");
            return;
        }

        MessageBox.Show(this, message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void AppendLog(string message)
    {
        if (_txtLog.IsDisposed) return;
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (_txtLog.Lines.Length > 400)
        {
            var keep = _txtLog.Lines.Skip(_txtLog.Lines.Length - 300).ToArray();
            _txtLog.Lines = keep;
        }
        _txtLog.AppendText(line + Environment.NewLine);
        _txtLog.SelectionStart = _txtLog.TextLength;
        _txtLog.ScrollToCaret();
    }

    private void SafeInvoke(Action action)
    {
        if (_closing || IsDisposed) return;
        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (ObjectDisposedException)
        {
            // 窗口关闭中
        }
        catch (InvalidOperationException)
        {
            // 句柄已销毁
        }
    }

    private void BrowseCacheDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择本地缓存目录（建议 SSD，不要选网络盘）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            SelectedPath = Directory.Exists(_txtCacheDir.Text) ? _txtCacheDir.Text : @"D:\NasCache",
        };
        if (DialogResult.OK == dialog.ShowDialog(this) && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _txtCacheDir.Text = dialog.SelectedPath;
        }
    }

    private void OpenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            MessageBox.Show(this, "目录不存在：" + path, "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开目录：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenLog()
    {
        var logPath = _log != null
            ? _activePool?.Cache.EffectiveLogFile
            : Path.Combine(_txtCacheDir.Text.Trim(), "logs", "nascache.log");

        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
        {
            MessageBox.Show(this, "日志文件还不存在，先挂载运行一段时间。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开日志：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cacheSwitchBusy)
        {
            e.Cancel = true;
            try { _profileWarmCts?.Cancel(); } catch { /* ignore */ }
            MessageBox.Show(this, "一键预热加速正在收尾并重新挂载虚拟盘，请稍候（已触发停止预热）再关闭程序。",
                "一键预热加速", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!_exitRequested && _prefs.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray(true);
            return;
        }

        if (_hasPendingChanges && !_closing)
        {
            var choice = MessageBox.Show(this,
                "有尚未应用的设置更改。\r\n\r\n要先保存再退出吗？\r\n" +
                "选“否”会丢弃这些更改，选“取消”则返回程序。",
                "退出", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (choice == DialogResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (choice == DialogResult.Yes)
            {
                var pending = BuildPool(out var pendingError);
                if (pending == null)
                {
                    MessageBox.Show(this, pendingError ?? "设置不完整，无法保存。", "无法保存设置",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    e.Cancel = true;
                    return;
                }

                _pool = pending;
                _options = pending.Cache;
                SaveSettings(pending.Cache);
                SavePool();
            }
        }

        if (!_exitRequested && _instance != null)
        {
            var result = MessageBox.Show(this, "虚拟盘仍在使用中，退出会卸载它。确定退出吗？", "退出",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _closing = true;
        _timer.Stop();
        try { _profileWarmCts?.Cancel(); } catch { /* ignore */ }
        Unmount();

        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
    }

    // ================= 托盘 / 自启 =================

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (_, _) => RestoreWindow());
        menu.Items.Add("挂载 / 重新挂载", null, (_, _) => { if (!_closing) MountOrRemount(); });
        menu.Items.Add("卸载", null, (_, _) => { if (_instance != null && !_closing && !_cacheSwitchBusy) UnmountByUser(); });
        menu.Items.Add("打开缓存目录", null, (_, _) => OpenPath(_txtCacheDir.Text.Trim()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) =>
        {
            _exitRequested = true;
            Close();
        });

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "NasCache 未挂载",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => RestoreWindow();
    }

    private void OnShown(object? sender, EventArgs e)
    {
        if (!_autoStart) return;

        var mounted = MountOrRemount(silent: true);
        if (mounted && _prefs.MinimizeToTray) HideToTray(false);
    }

    private void HideToTray(bool balloon)
    {
        Hide();
        if (balloon)
        {
            _tray?.ShowBalloonTip(2500, "NasCache 仍在后台运行",
                "虚拟盘保持挂载。双击托盘图标可重新打开窗口；右键可卸载或退出。", ToolTipIcon.Info);
        }
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 清理缓存根下已不属于当前后端的子目录。
    /// 后端 Id 由路径派生，改过路径或删过后端后旧目录就永远无主，占着 SSD 不会再被读写。
    /// 只删「后端 Id 形状且不在当前列表里」的目录，删前把清单给用户看一眼。
    /// </summary>
    private void PruneOrphanCacheDirectories()
    {
        if (_router == null)
        {
            ShowHint("提示", "请先挂载虚拟盘再清理：需要当前后端列表才能判断哪些缓存目录已经无主。");
            return;
        }

        var router = _router;
        var known = router.Backends.Select(b => b.Id).ToList();
        IReadOnlyList<PruneCandidate> found;
        try
        {
            Cursor = Cursors.WaitCursor;
            found = Task.Run(() => CacheRootPruner.Find(router.Options.CacheRoot, known)).GetAwaiter().GetResult();
        }
        finally
        {
            Cursor = Cursors.Default;
        }

        if (found.Count == 0)
        {
            ShowHint("提示", "没有发现无主缓存目录。");
            return;
        }

        var total = found.Sum(f => f.Bytes);
        var lines = string.Join(Environment.NewLine,
            found.Take(10).Select(f => $"  {f.Name}  {CacheStatsSnapshot.FormatSize(f.Bytes)}  {f.Files} 个文件"));
        if (found.Count > 10) lines += Environment.NewLine + $"  ……共 {found.Count} 个";

        var answer = MessageBox.Show(this,
            $"以下目录已不属于当前任何后端，删除后只会丢掉缓存（后端文件不受影响）：" +
            $"{Environment.NewLine}{Environment.NewLine}{lines}{Environment.NewLine}{Environment.NewLine}" +
            $"共 {CacheStatsSnapshot.FormatSize(total)}。确定删除？",
            "清理无用缓存目录", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        var result = router.PruneOrphanCacheDirectories(dryRun: false);
        AppendLog($"清理无主缓存目录：删除 {result.RemovedCount} 个，释放 {CacheStatsSnapshot.FormatSize(result.FreedBytes)}" +
                  (result.SkippedCount > 0 ? $"，跳过 {result.SkippedCount} 个" : string.Empty) +
                  (result.FailedCount > 0 ? $"，失败 {result.FailedCount} 个（可能正被占用）" : string.Empty) +
                  (result.AbortReason != null ? $"，已放弃：{result.AbortReason}" : string.Empty));
    }

    private static bool SetAutoStart(bool enable, out string error)
    {
        error = string.Empty;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            error = "无法确定程序路径，请把 exe 放到固定目录后再试。";
            return false;
        }

        var (code, output) = enable
            ? RunProcess("schtasks.exe",
                $"/Create /TN \"{AutoStartTaskName}\" /TR \"\\\"{exe}\\\" --autostart\" /SC ONLOGON /RL HIGHEST /F")
            : RunProcess("schtasks.exe", $"/Delete /TN \"{AutoStartTaskName}\" /F");

        if (enable && code != 0)
        {
            error = $"创建计划任务失败（退出码 {code}）：\r\n{output.Trim()}";
            return false;
        }

        return true;
    }

    private static bool IsAutoStartEnabled() =>
        RunProcess("schtasks.exe", $"/Query /TN \"{AutoStartTaskName}\"").Code == 0;

    private static (int Code, string Output) RunProcess(string fileName, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(info);
            if (process == null) return (-1, "无法启动 " + fileName);
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000)) return (-1, output);
            return (process.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private sealed class UiPrefs
    {
        public bool MinimizeToTray { get; set; } = true;
        public bool AutoStart { get; set; }

        /// <summary>「提示类弹窗不再重复提醒」的总开关：只影响信息性提示，可被拒绝的校验永不休眠。</summary>
        public bool SuppressHints { get; set; }

        private static string FilePath => Path.Combine(DataDirectory, "ui-prefs.json");

        public static UiPrefs Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new UiPrefs();
                return JsonSerializer.Deserialize<UiPrefs>(File.ReadAllText(FilePath)) ?? new UiPrefs();
            }
            catch
            {
                return new UiPrefs();
            }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.WriteAllText(FilePath,
                    JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
                // 保存失败不影响运行
            }
        }
    }

    private sealed class GuiDokanLogger : DokanNet.Logging.ILogger
    {
        private readonly Log _log;

        public GuiDokanLogger(Log log) => _log = log;

        public bool DebugEnabled => _log.MinLevel <= LogLevel.Debug;

        public void Debug(string format, params object[] args) => _log.Debug("dokan: " + Format(format, args));
        public void Info(string format, params object[] args) => _log.Info("dokan: " + Format(format, args));
        public void Warn(string format, params object[] args) => _log.Warn("dokan: " + Format(format, args));
        public void Error(string format, params object[] args) => _log.Error("dokan: " + Format(format, args));
        public void Fatal(string format, params object[] args) => _log.Error("dokan fatal: " + Format(format, args));

        public void Dispose()
        {
        }

        private static string Format(string format, object[] args)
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
