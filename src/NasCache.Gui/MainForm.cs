using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private const string AutoStartTaskName = "NasCacheAccel";

    private readonly ComboBox _cboSource = new();
    private readonly ComboBox _cboMount = new();
    private readonly TextBox _txtCacheDir = new();
    private readonly RadioButton _rdoSsdOnly = new();
    private readonly RadioButton _rdoRamSsd = new();
    private readonly NumericUpDown _numSsdGb = new();
    private readonly NumericUpDown _numRamMb = new();
    private readonly NumericUpDown _numMaxFileMb = new();
    private readonly RadioButton _rdoReadWrite = new();
    private readonly RadioButton _rdoReadOnly = new();
    private readonly CheckBox _chkMinimizeTray = new();
    private readonly CheckBox _chkAutoStart = new();
    private readonly Label _lblRatioHint = new();
    private readonly Label _lblStatus = new();
    private readonly Label _lblHit = new();
    private readonly Label _lblRead = new();
    private readonly Label _lblNet = new();
    private readonly Label _lblEvict = new();
    private readonly Label _lblSsd = new();
    private readonly Label _lblRam = new();
    private readonly Label _lblFiles = new();
    private readonly Label _lblOpenHit = new();
    private readonly ProgressBar _barSsd = new();
    private readonly Panel _chart = new();
    private readonly List<double> _hitHistory = new();
    private readonly TextBox _txtLog = new();
    private readonly Button _btnMount = new();
    private readonly Button _btnUnmount = new();
    private readonly Button _btnWarm = new();
    private readonly Button _btnWarmCancel = new();
    private readonly Timer _timer = new();
    private NotifyIcon? _tray;

    private CacheEngine? _engine;
    private Log? _log;
    private Dokan? _dokan;
    private DokanInstance? _instance;
    private DokanFileSystem? _fileSystem;
    private CacheOptions? _activeOptions;
    private CacheOptions _options = new();
    private CancellationTokenSource? _warmCts;
    private UiPrefs _prefs = new();
    private readonly bool _autoStart;
    private bool _exitRequested;
    private bool _loading;
    private bool _closing;

    public MainForm(bool autoStart = false)
    {
        _autoStart = autoStart;
        _prefs = UiPrefs.Load();
        BuildUi();
        LoadSettings();
        UpdateStatus();
        UpdateButtons();
        SetupTray();
        Shown += OnShown;

        _timer.Interval = 1000;
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    // ---------------- UI ----------------

    private void BuildUi()
    {
        Text = "NasCache - 慢速目录缓存加速";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(980, 940);
        MinimumSize = new Size(900, 860);
        Font = new Font("Microsoft YaHei UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;

        // 加速设置：每行用 FlowLayoutPanel 顺序排列，避免文字变长后与下一个控件重叠
        var settings = new GroupBox
        {
            Text = "加速设置",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 4, 10, 10),
        };

        var settingsRows = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 10,
            Margin = Padding.Empty,
        };
        settingsRows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (var i = 0; i < 10; i++) settingsRows.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _cboSource.DropDownStyle = ComboBoxStyle.DropDown;
        _cboSource.Width = 360;
        _cboMount.DropDownStyle = ComboBoxStyle.DropDown;
        _cboMount.Width = 90;

        var btnRefresh = new Button { Text = "刷新", Size = new Size(64, 27) };
        btnRefresh.Click += (_, _) => RefreshSources(ResolveBackendPath(_cboSource.Text));

        var btnBrowseSource = new Button { Text = "浏览...", Size = new Size(64, 27) };
        btnBrowseSource.Click += (_, _) => BrowseSource();

        var btnOpenTarget = new Button { Text = "打开", Size = new Size(64, 27) };
        btnOpenTarget.Click += (_, _) => OpenPath(ResolveBackendPath(_cboSource.Text));

        var btnBrowseCache = new Button { Text = "选择...", Size = new Size(64, 27) };
        btnBrowseCache.Click += (_, _) => BrowseCacheDirectory();

        var btnAdvanced = new Button { Text = "高级设置...", Size = new Size(96, 27) };
        btnAdvanced.Click += (_, _) => OpenAdvancedSettings();

        _rdoSsdOnly.Text = "只用 SSD（二级）";
        _rdoSsdOnly.AutoSize = true;
        _rdoSsdOnly.Checked = false;

        _rdoRamSsd.Text = "内存（一级）+ SSD（二级）";
        _rdoRamSsd.AutoSize = true;
        _rdoRamSsd.Checked = true;

        _numSsdGb.Width = 70;
        _numSsdGb.Minimum = 1;
        _numSsdGb.Maximum = 10000;
        _numSsdGb.Value = 5;

        _numRamMb.Width = 90;
        _numRamMb.Minimum = 0;
        _numRamMb.Maximum = 262144;
        _numRamMb.Increment = 256;
        _numRamMb.Value = 1024;

        _numMaxFileMb.Width = 90;
        _numMaxFileMb.Minimum = 0;
        _numMaxFileMb.Maximum = 262144;
        _numMaxFileMb.Increment = 16;
        _numMaxFileMb.Value = 64;

        _rdoReadWrite.Text = "读写";
        _rdoReadWrite.AutoSize = true;
        _rdoReadWrite.Checked = true;

        _rdoReadOnly.Text = "只读";
        _rdoReadOnly.AutoSize = true;

        _chkMinimizeTray.Text = "关闭窗口时最小化到托盘";
        _chkMinimizeTray.AutoSize = true;

        _chkAutoStart.Text = "开机自启（登录后自动挂载）";
        _chkAutoStart.AutoSize = true;

        settingsRows.Controls.Add(NewRow(
            NewLabel("后端目录："),
            _cboSource,
            btnRefresh,
            btnBrowseSource,
            btnOpenTarget), 0, 0);

        settingsRows.Controls.Add(NewRow(
            NewLabel("挂载盘符："),
            _cboMount,
            NewLabel("（程序通过该盘符访问才走缓存）", Color.Gray)), 0, 1);

        settingsRows.Controls.Add(NewRow(
            NewLabel("SSD 缓存目录："),
            _txtCacheDir,
            btnBrowseCache), 0, 2);

        settingsRows.Controls.Add(NewRow(
            NewLabel("缓存模式："),
            _rdoSsdOnly,
            _rdoRamSsd), 0, 3);

        _lblRatioHint.AutoSize = true;
        _lblRatioHint.ForeColor = Color.Gray;
        _lblRatioHint.Margin = new Padding(0, 2, 10, 2);

        settingsRows.Controls.Add(NewRow(
            NewLabel("SSD 上限："),
            _numSsdGb,
            NewLabel("GB"),
            NewLabel("内存上限："),
            _numRamMb,
            NewLabel("MB")), 0, 4);

        settingsRows.Controls.Add(NewRow(_lblRatioHint), 0, 5);

        settingsRows.Controls.Add(NewRow(
            NewLabel("访问模式："),
            _rdoReadWrite,
            _rdoReadOnly,
            NewLabel("只读时拒绝写入后端目录", Color.Gray)), 0, 6);

        settingsRows.Controls.Add(NewRow(
            NewLabel("单文件上限："),
            _numMaxFileMb,
            NewLabel("MB（0 = 不限，超过改走大文件块缓存）", Color.Gray)), 0, 7);

        settingsRows.Controls.Add(NewRow(
            NewLabel("程序选项："),
            _chkMinimizeTray,
            _chkAutoStart), 0, 8);

        settingsRows.Controls.Add(NewRow(
            NewLabel("高级配置："),
            btnAdvanced), 0, 9);

        settings.Controls.Add(settingsRows);

        _txtCacheDir.Width = 500;

        _chkMinimizeTray.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            _prefs.MinimizeToTray = _chkMinimizeTray.Checked;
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

        _rdoSsdOnly.CheckedChanged += (_, _) =>
        {
            _numRamMb.Enabled = _rdoRamSsd.Checked;
            UpdateRatioHint();
        };
        _rdoRamSsd.CheckedChanged += (_, _) =>
        {
            _numRamMb.Enabled = _rdoRamSsd.Checked;
            UpdateRatioHint();
        };
        _numSsdGb.ValueChanged += (_, _) => UpdateRatioHint();
        _numRamMb.ValueChanged += (_, _) => UpdateRatioHint();

        // 状态区
        var status = new GroupBox
        {
            Text = "缓存状态",
            Dock = DockStyle.Fill,
            Padding = new Padding(12, 4, 12, 10),
        };

        _lblStatus.Text = "状态：未挂载";
        _lblStatus.Font = new Font(Font, FontStyle.Bold);
        _lblStatus.AutoSize = true;
        _lblStatus.Margin = new Padding(0, 4, 0, 8);

        var metrics = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = Padding.Empty,
        };

        var metricLabels = new[]
        {
            _lblHit, _lblRead, _lblNet, _lblEvict,
            _lblSsd, _lblRam, _lblFiles, _lblOpenHit,
        };
        foreach (var label in metricLabels)
        {
            label.AutoSize = true;
            label.Margin = new Padding(0, 3, 24, 3);
            metrics.Controls.Add(label);
        }

        _barSsd.Height = 14;
        _barSsd.Dock = DockStyle.Fill;
        _barSsd.Margin = new Padding(0, 8, 0, 8);

        _chart.Dock = DockStyle.Fill;
        _chart.Margin = new Padding(0, 4, 0, 0);
        _chart.BackColor = Color.White;
        _chart.BorderStyle = BorderStyle.FixedSingle;
        _chart.Paint += DrawHitChart;

        var statusPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 4,
            Margin = Padding.Empty,
        };
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 130F));

        statusPanel.Controls.Add(_lblStatus, 0, 0);
        statusPanel.Controls.Add(metrics, 0, 1);
        statusPanel.Controls.Add(_barSsd, 0, 2);
        statusPanel.Controls.Add(_chart, 0, 3);

        status.Controls.Add(statusPanel);

        // 日志
        var logGroup = new GroupBox
        {
            Text = "运行日志",
            Dock = DockStyle.Fill,
            Padding = new Padding(8, 4, 8, 8),
        };

        _txtLog.Dock = DockStyle.Fill;
        _txtLog.Multiline = true;
        _txtLog.ReadOnly = true;
        _txtLog.ScrollBars = ScrollBars.Vertical;
        _txtLog.Font = new Font("Consolas", 9F);
        _txtLog.BackColor = Color.White;
        _txtLog.BorderStyle = BorderStyle.None;
        logGroup.Controls.Add(_txtLog);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(12, 10, 12, 8),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 330F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 170F));
        root.Controls.Add(settings, 0, 0);
        root.Controls.Add(status, 0, 1);
        root.Controls.Add(logGroup, 0, 2);

        // 窗口高度不足时整体滚动，保证日志与状态区不被压扁
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(root);
        Controls.Add(scroll);

        // 底部按钮
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 10, 12, 10),
            WrapContents = false,
        };

        _btnMount.Text = "挂载";
        _btnMount.Size = new Size(110, 32);
        _btnMount.Click += (_, _) => MountOrRemount();
        buttons.Controls.Add(_btnMount);

        _btnUnmount.Text = "卸载";
        _btnUnmount.Size = new Size(84, 32);
        _btnUnmount.Click += (_, _) => UnmountByUser();
        buttons.Controls.Add(_btnUnmount);

        var btnPurge = new Button { Text = "清空缓存", Size = new Size(96, 32) };
        btnPurge.Click += (_, _) => PurgeCache();
        buttons.Controls.Add(btnPurge);

        var btnOpenCache = new Button { Text = "打开缓存目录", Size = new Size(116, 32) };
        btnOpenCache.Click += (_, _) => OpenPath(_txtCacheDir.Text.Trim());
        buttons.Controls.Add(btnOpenCache);

        var btnOpenLog = new Button { Text = "打开日志", Size = new Size(96, 32) };
        btnOpenLog.Click += (_, _) => OpenLog();
        buttons.Controls.Add(btnOpenLog);

        _btnWarm.Text = "预热目录...";
        _btnWarm.Size = new Size(124, 32);
        _btnWarm.Click += (_, _) => WarmDirectory();
        buttons.Controls.Add(_btnWarm);

        _btnWarmCancel.Text = "停止预热";
        _btnWarmCancel.Size = new Size(88, 32);
        _btnWarmCancel.Visible = false;
        _btnWarmCancel.Click += (_, _) => _warmCts?.Cancel();
        buttons.Controls.Add(_btnWarmCancel);

        Controls.Add(buttons);

        FormClosing += OnFormClosing;
        SystemEvents.SessionEnding += (_, _) => _exitRequested = true;
    }

    /// <summary>按内存/SSD 上限给出容量比例提示（建议 SSD ≥ 内存 × 5）。</summary>
    private void UpdateRatioHint()
    {
        if (!_rdoRamSsd.Checked)
        {
            _lblRatioHint.Text = "提示：只用 SSD 时建议不低于 5GB";
            _lblRatioHint.ForeColor = Color.Gray;
            return;
        }

        var ramMb = (double)_numRamMb.Value;
        var ssdMb = (double)_numSsdGb.Value * 1024d;
        if (ramMb <= 0)
        {
            _lblRatioHint.Text = "提示：内存上限为 0，实际只使用 SSD";
            _lblRatioHint.ForeColor = Color.Gray;
            return;
        }

        var ratio = ssdMb / ramMb;
        if (ratio < 5)
        {
            _lblRatioHint.Text = $"提示：建议 SSD ≥ 内存 × 5（当前约 1:{ratio:0.#}）";
            _lblRatioHint.ForeColor = Color.FromArgb(196, 96, 0);
        }
        else
        {
            _lblRatioHint.Text = $"提示：内存:SSD ≈ 1:{ratio:0.#}，比例合理（建议 ≥ 1:5）";
            _lblRatioHint.ForeColor = Color.Gray;
        }
    }

    private static FlowLayoutPanel NewRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 1, 0, 1),
            Padding = Padding.Empty,
        };

        foreach (var control in controls)
        {
            control.Margin = new Padding(0, 2, 10, 2);
            row.Controls.Add(control);
        }

        return row;
    }

    private static Label NewLabel(string text, Color? color = null)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(0, 8, 10, 3),
        };
        if (color.HasValue) label.ForeColor = color.Value;
        return label;
    }


    // ---------------- 设置存取 ----------------

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            _options = File.Exists(ConfigPath) ? CacheOptions.Load(ConfigPath) : new CacheOptions();
        }
        catch
        {
            _options = new CacheOptions();
        }

        ApplyOptionsToBaseControls(_options);

        _chkMinimizeTray.Checked = _prefs.MinimizeToTray;
        _chkAutoStart.Checked = IsAutoStartEnabled();
        _prefs.AutoStart = _chkAutoStart.Checked;
        _loading = false;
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

    private void ApplyOptionsToBaseControls(CacheOptions options)
    {
        _loading = true;
        RefreshSources(options.BackendPath);
        FillMountLetters(options.MountPoint);
        _txtCacheDir.Text = options.CacheDirectory;
        _numSsdGb.Value = Clamp((decimal)options.SsdCacheSizeGb, _numSsdGb.Minimum, _numSsdGb.Maximum);
        _numRamMb.Value = Clamp(options.RamCacheSizeMb, (int)_numRamMb.Minimum, (int)_numRamMb.Maximum);
        _rdoRamSsd.Checked = options.RamCacheEnabled;
        _rdoSsdOnly.Checked = !options.RamCacheEnabled;
        _numRamMb.Enabled = options.RamCacheEnabled;
        _rdoReadWrite.Checked = !options.ReadOnly;
        _rdoReadOnly.Checked = options.ReadOnly;
        _numMaxFileMb.Value = Clamp((decimal)options.MaxCacheFileSizeMb, _numMaxFileMb.Minimum, _numMaxFileMb.Maximum);
        UpdateRatioHint();
        _loading = false;
    }

    private void OpenAdvancedSettings()
    {
        using var form = new AdvancedSettingsForm(_options, ConfigPath);
        if (form.ShowDialog(this) != DialogResult.OK) return;

        _options = form.Options;
        ApplyOptionsToBaseControls(_options);
        SaveSettings(_options);
        AppendLog("高级设置已保存，重新挂载后生效。");
    }

    private static CacheOptions Clone(CacheOptions source)
    {
        var json = JsonSerializer.Serialize(source, CacheOptions.JsonOptions);
        return JsonSerializer.Deserialize<CacheOptions>(json, CacheOptions.JsonOptions) ?? new CacheOptions();
    }

    private static decimal Clamp(decimal value, decimal min, decimal max) =>
        value < min ? min : value > max ? max : value;

    private void RefreshSources(string? select)
    {
        _cboSource.Items.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var network = Registry.CurrentUser.OpenSubKey("Network");
            if (network != null)
            {
                foreach (var name in network.GetSubKeyNames())
                {
                    using var sub = network.OpenSubKey(name);
                    if (sub?.GetValue("RemotePath") is not string remote || !remote.StartsWith(@"\\")) continue;
                    var display = $"{name.ToUpperInvariant()}: → {remote.TrimEnd('\\')}";
                    if (seen.Add(display)) _cboSource.Items.Add(display);
                }
            }
        }
        catch
        {
            // 读取映射盘列表失败时允许手工输入
        }

        if (!string.IsNullOrWhiteSpace(select) && !seen.Contains(select))
            _cboSource.Items.Add($"未保存的路径 → {select}");

        if (!string.IsNullOrWhiteSpace(select)) _cboSource.Text = select;
        else if (_cboSource.Items.Count > 0) _cboSource.SelectedIndex = 0;
        else _cboSource.Text = @"\\NAS\Games";
    }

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
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        var arrow = text.IndexOf('→');
        if (arrow >= 0) text = text[(arrow + 1)..].Trim();

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
            return text.TrimEnd('\\');

        if (Regex.IsMatch(text, @"^[A-Za-z]:\\?$"))
        {
            var drive = char.ToUpperInvariant(text[0]).ToString();
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey($@"Network\{drive}");
                if (key?.GetValue("RemotePath") is string remote && remote.StartsWith(@"\\"))
                    return remote.TrimEnd('\\');
            }
            catch
            {
                // 忽略，按本地路径处理
            }

            return Path.GetFullPath(drive + Path.DirectorySeparatorChar);
        }

        try
        {
            if (Path.IsPathRooted(text))
            {
                var full = Path.GetFullPath(text);
                var root = Path.GetPathRoot(full);
                return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                    ? full
                    : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
        }
        catch
        {
            // 无效路径交给后续校验提示用户
        }

        return text;
    }

    private CacheOptions? BuildOptions(out string? error)
    {
        error = null;
        var backend = ResolveBackendPath(_cboSource.Text);
        if (string.IsNullOrWhiteSpace(backend))
        {
            error = "请选择或填写后端目录（UNC 网络共享或本地 HDD 目录）。";
            return null;
        }
        var isUnc = backend.StartsWith(@"\\", StringComparison.Ordinal);
        var isLocalAbsolute = backend.Length >= 3 && backend[1] == ':' && Path.IsPathRooted(backend);
        if (!isUnc && !isLocalAbsolute)
        {
            error = "后端目录必须是 UNC 网络共享（\\\\服务器\\共享）或本地绝对路径（例如 E:\\Games）。";
            return null;
        }
        if (!Directory.Exists(backend))
        {
            error = $"无法访问后端目录：{backend}\r\n请确认目录存在；UNC 路径还需确认网络共享可访问。";
            return null;
        }

        var mount = CacheOptions.NormalizeMountPoint(_cboMount.Text);
        if (Directory.Exists(mount + "\\"))
        {
            error = $"盘符 {mount} 已被占用，请换一个。";
            return null;
        }

        var cacheDir = _txtCacheDir.Text.Trim();
        if (string.IsNullOrWhiteSpace(cacheDir))
        {
            error = "请选择本地 SSD 缓存目录。";
            return null;
        }

        try
        {
            cacheDir = Path.GetFullPath(cacheDir);
            var root = Path.GetPathRoot(cacheDir);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                error = "缓存目录必须是本地磁盘路径，例如 D:\\NasCache。";
                return null;
            }
            if (new DriveInfo(root).DriveType == DriveType.Network)
            {
                error = "缓存目录不能放在网络盘上，否则起不到加速作用。";
                return null;
            }
        }
        catch (Exception ex)
        {
            error = "缓存目录无效：" + ex.Message;
            return null;
        }

        var options = Clone(_options);
        options.MountPoint = mount;
        options.BackendPath = backend;
        options.CacheDirectory = cacheDir;
        options.SsdCacheSizeGb = (double)_numSsdGb.Value;
        options.RamCacheEnabled = _rdoRamSsd.Checked;
        options.RamCacheSizeMb = _rdoRamSsd.Checked ? (int)_numRamMb.Value : 0;
        options.ReadOnly = _rdoReadOnly.Checked;
        options.MaxCacheFileSizeMb = (double)_numMaxFileMb.Value;
        options.Normalize();
        return options;
    }

    // ---------------- 挂载 / 卸载 ----------------

    private bool MountOrRemount(bool silent = false)
    {
        if (_instance != null)
        {
            if (!silent)
            {
                var result = MessageBox.Show(this,
                    "修改设置需要重新挂载虚拟盘。\r\n正在运行的游戏可能读取失败，确定继续吗？",
                    "重新挂载", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (result != DialogResult.Yes) return false;
            }

            Unmount();
        }

        var options = BuildOptions(out var error);
        if (options == null)
        {
            if (silent) AppendLog("自动挂载失败：" + (error ?? "参数有误"));
            else MessageBox.Show(this, error ?? "参数有误", "无法挂载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        CacheEngine? engine = null;
        Log? log = null;
        Dokan? dokan = null;
        DokanInstance? instance = null;
        try
        {
            Directory.CreateDirectory(options.CacheDirectory);
            log = new Log(options.EffectiveLogFile, Log.ParseLevel(options.LogLevel), false);
            engine = new CacheEngine(options, log);
            engine.Initialize();
            engine.OnStats = snapshot => SafeInvoke(() => AppendLog("[统计] " + snapshot.ToConsoleLine()));

            var fileSystem = new DokanFileSystem(engine, options, log);
            dokan = new Dokan(new GuiDokanLogger(log));
            instance = new DokanInstanceBuilder(dokan)
                .ConfigureOptions(o =>
                {
                    o.Options = DokanOptions.FixedDrive;
                    o.MountPoint = options.MountPoint + "\\";
                    o.TimeOut = TimeSpan.FromSeconds(30);
                    o.SingleThread = false;
                })
                .Build(fileSystem);

            _engine = engine;
            _log = log;
            _dokan = dokan;
            _instance = instance;
            _fileSystem = fileSystem;
            _activeOptions = options;
            _options = Clone(options);
            _hitHistory.Clear();

            SaveSettings(options);
            UpdateButtons();
            UpdateStatus();
            AppendLog($"已挂载 {options.MountPoint}\\ → {options.BackendPath}");
            AppendLog($"缓存目录 {options.CacheDirectory}；SSD 上限 {options.SsdCacheSizeGb:0.#} GB；" +
                      (options.RamCacheEnabled ? $"RAM 上限 {options.RamCacheSizeMb} MB" : "仅使用 SSD 缓存"));
            AppendLog($"单文件缓存上限 {options.MaxCacheFileSizeMb:0.#} MB；" +
                      (_chkMinimizeTray.Checked ? "关闭窗口最小化到托盘" : "关闭窗口即退出"));
            return true;
        }
        catch (Exception ex)
        {
            try { instance?.Dispose(); } catch { /* ignore */ }
            try { dokan?.Dispose(); } catch { /* ignore */ }
            try { engine?.Dispose(); } catch { /* ignore */ }
            try { log?.Dispose(); } catch { /* ignore */ }

            var hint = ex is DllNotFoundException
                ? "未找到 Dokan 驱动，请先安装 C:\\Program Files\\Dokan 下的驱动。"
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

    private void UnmountByUser()
    {
        if (_instance == null) return;
        var result = MessageBox.Show(this, "确定卸载虚拟盘？正在运行的游戏会读取失败。", "卸载",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (result != DialogResult.Yes) return;
        Unmount();
    }

    private void Unmount()
    {
        try { _warmCts?.Cancel(); } catch { /* ignore */ }
        try { _instance?.Dispose(); } catch (Exception ex) { AppendLog("卸载异常：" + ex.Message); }
        _instance = null;

        try { _dokan?.Dispose(); } catch { /* ignore */ }
        _dokan = null;
        _fileSystem = null;

        try { _engine?.Dispose(); } catch { /* ignore */ }
        _engine = null;

        try { _log?.Dispose(); } catch { /* ignore */ }
        _log = null;

        _activeOptions = null;
        AppendLog("已卸载虚拟盘。");
        UpdateButtons();
        UpdateStatus();
    }

    private void PurgeCache()
    {
        if (MessageBox.Show(this, "确定清空 SSD 缓存？下次读取会重新从后端目录拉取。", "清空缓存",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        try
        {
            if (_engine != null)
            {
                _engine.Purge();
            }
            else
            {
                var cacheDir = _txtCacheDir.Text.Trim();
                if (string.IsNullOrWhiteSpace(cacheDir)) return;
                var probe = new CacheOptions
                {
                    BackendPath = _txtCacheDir.Text,
                    CacheDirectory = cacheDir,
                    SsdCacheSizeGb = 1,
                    RamCacheEnabled = false,
                    StatsIntervalSeconds = 3600,
                };
                probe.Normalize();
                using var log = new Log(Path.Combine(cacheDir, "logs", "nascache.log"), LogLevel.Warn, false);
                using var engine = new CacheEngine(probe, log);
                engine.Initialize();
                engine.Purge();
            }

            AppendLog("缓存已清空。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "清空缓存失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---------------- 状态刷新 ----------------

    private void UpdateStatus()
    {
        if (_engine == null)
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
            _barSsd.Value = 0;
            _chart.Invalidate();
            UpdateTrayText(null);
            return;
        }

        var options = _activeOptions!;
        var snapshot = _engine.Snapshot();

        _lblStatus.Text = $"状态：已挂载 {options.MountPoint}\\ → {options.BackendPath}";
        _lblHit.Text = $"命中率：{snapshot.HitRate:P1}";
        _lblRead.Text = $"读取量：{CacheStatsSnapshot.FormatSize(snapshot.ReadBytes)}";
        _lblNet.Text = $"后端流量：{CacheStatsSnapshot.FormatSize(snapshot.NetworkReadBytes)}";
        _lblEvict.Text = $"淘汰：{snapshot.Evictions} 个 / {CacheStatsSnapshot.FormatSize(snapshot.EvictedBytes)}";
        var totalSsdBytes = snapshot.CachedBytes + snapshot.ChunkCachedBytes;
        _lblSsd.Text = "SSD 已用：" + (options.SsdCacheSizeBytes == long.MaxValue
            ? $"{CacheStatsSnapshot.FormatSize(totalSsdBytes)} / 不限"
            : $"{CacheStatsSnapshot.FormatSize(totalSsdBytes)} / {CacheStatsSnapshot.FormatSize(options.SsdCacheSizeBytes)}");
        _lblRam.Text = "RAM 已用：" + (options.RamCacheEnabled
            ? $"{CacheStatsSnapshot.FormatSize(snapshot.RamCachedBytes)} / {options.RamCacheSizeMb} MB" +
              (snapshot.RamChunkBytes > 0
                  ? $"（热块 {CacheStatsSnapshot.FormatSize(snapshot.RamChunkBytes)}）"
                  : string.Empty)
            : "未启用");
        _lblFiles.Text = $"缓存文件：{snapshot.CachedFiles.ToString(CultureInfo.InvariantCulture)}" +
                         $"（大文件块：{snapshot.ChunkCachedChunks.ToString(CultureInfo.InvariantCulture)}）";
        _lblOpenHit.Text = $"打开命中率：{snapshot.OpenHitRate:P1}";

        if (options.SsdCacheSizeBytes == long.MaxValue || options.SsdCacheSizeBytes <= 0)
        {
            _barSsd.Value = 0;
        }
        else
        {
            _barSsd.Value = (int)Math.Clamp(totalSsdBytes * 100 / options.SsdCacheSizeBytes, 0, 100);
        }

        UpdateTrayText(snapshot);
    }

    private void OnTick()
    {
        UpdateStatus();
        if (_engine != null)
        {
            _hitHistory.Add(_engine.Snapshot().HitRate);
            if (_hitHistory.Count > 180) _hitHistory.RemoveAt(0);
        }

        _chart.Invalidate();
    }

    private void DrawHitChart(object? sender, PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.Clear(Color.White);

        var plot = new Rectangle(10, 20, Math.Max(10, _chart.Width - 20), Math.Max(10, _chart.Height - 38));
        using var gridPen = new Pen(Color.FromArgb(235, 235, 235));
        using var axisPen = new Pen(Color.FromArgb(210, 210, 210));
        using var font = new Font("Microsoft YaHei UI", 8F);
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

            using var linePen = new Pen(Color.FromArgb(0, 120, 215), 2F);
            graphics.DrawLines(linePen, points);
        }

        graphics.DrawString("100%", font, brush, plot.Right + 2, plot.Top - 2);
        graphics.DrawString("0%", font, brush, plot.Right + 2, plot.Bottom - 12);
        graphics.DrawString($"命中率曲线（最近 {_hitHistory.Count} 秒，每秒采样）", font, brush,
            plot.Left + 2, plot.Top - 16);
    }

    private void UpdateTrayText(CacheStatsSnapshot? snapshot)
    {
        if (_tray == null) return;
        if (_engine == null || snapshot == null || _activeOptions == null)
        {
            _tray.Text = "NasCache 未挂载";
            return;
        }

        _tray.Text = $"NasCache {_activeOptions.MountPoint} 命中 {snapshot.HitRate:P0}";
    }

    private void UpdateButtons()
    {
        var mounted = _instance != null;
        _btnMount.Text = mounted ? "重新挂载" : "挂载";
        _btnUnmount.Enabled = mounted;
        _btnWarm.Enabled = mounted && _warmCts == null;
        _btnWarmCancel.Visible = _warmCts != null;
    }

    // ---------------- 工具 ----------------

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

    private void BrowseSource()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择后端目录：可以是 UNC 网络共享，也可以是本地 HDD 目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (DialogResult.OK == dialog.ShowDialog(this) && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            var path = dialog.SelectedPath.TrimEnd('\\');
            if (!Directory.Exists(path))
            {
                MessageBox.Show(this, "目录不存在或无法访问：" + path, "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            RefreshSources(path);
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
            ? _activeOptions?.EffectiveLogFile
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
        if (!_exitRequested && _prefs.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray(true);
            return;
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
        try { _warmCts?.Cancel(); } catch { /* ignore */ }
        Unmount();

        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
    }

    // ---------------- 托盘 / 自启 / 预热 ----------------

    private void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (_, _) => RestoreWindow());
        menu.Items.Add("挂载 / 重新挂载", null, (_, _) => { if (!_closing) MountOrRemount(); });
        menu.Items.Add("卸载", null, (_, _) => { if (_instance != null && !_closing) UnmountByUser(); });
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

    private void WarmDirectory()
    {
        if (_engine == null || _activeOptions == null)
        {
            MessageBox.Show(this, "请先挂载虚拟盘，然后再预热目录。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var root = _activeOptions.MountPoint + "\\";
        var initial = root;
        if (!string.IsNullOrWhiteSpace(_prefs.LastWarmPath))
        {
            var candidate = Path.Combine(root, _prefs.LastWarmPath);
            if (Directory.Exists(candidate)) initial = candidate;
        }

        using var dialog = new FolderBrowserDialog
        {
            Description = $"选择要预热的目录（在 {_activeOptions.MountPoint}\\ 虚拟盘内选择）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            SelectedPath = initial,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var selected = dialog.SelectedPath;
        if (!selected.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"请在 {_activeOptions.MountPoint}\\ 虚拟盘内选择目录。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var virtualPath = selected[root.Length..];
        if (virtualPath.Length == 0) virtualPath = "\\";
        _prefs.LastWarmPath = virtualPath.TrimStart('\\');
        _prefs.Save();

        var engine = _engine;
        var backendRoot = _activeOptions.BackendPath;
        var cts = new CancellationTokenSource();
        _warmCts = cts;
        UpdateButtons();
        AppendLog($"开始预热 {selected}（后台进行，可点“停止预热”）");

        Task.Run(() =>
        {
            try
            {
                var lastReport = DateTime.UtcNow;
                var result = CacheWarmer.Warm(engine, backendRoot, virtualPath, cts.Token, message =>
                {
                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds < 500) return;
                    lastReport = now;
                    SafeInvoke(() => AppendLog(message));
                });

                var skipped = result.SkippedFiles > 0
                    ? $"，跳过 {result.SkippedFiles} 个大文件（{CacheStatsSnapshot.FormatSize(result.SkippedBytes)}）"
                    : string.Empty;
                SafeInvoke(() => AppendLog(
                    $"预热完成：{result.Files} 个文件，{CacheStatsSnapshot.FormatSize(result.Bytes)}{skipped}，用时 {result.Elapsed:mm\\:ss}"));
            }
            catch (OperationCanceledException)
            {
                SafeInvoke(() => AppendLog("预热已停止。"));
            }
            catch (Exception ex)
            {
                SafeInvoke(() => AppendLog("预热失败：" + ex.Message));
            }
            finally
            {
                SafeInvoke(() =>
                {
                    if (ReferenceEquals(_warmCts, cts))
                    {
                        _warmCts = null;
                        cts.Dispose();
                    }

                    UpdateButtons();
                });
            }
        });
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
        public string? LastWarmPath { get; set; }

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
