using System.Diagnostics;
using System.Text.Json;
using NasCache.Core;

namespace NasCache.Gui;

internal sealed class AdvancedSettingsForm : Form
{
    private readonly string _configPath;
    private CacheOptions _options;

    private readonly CheckBox _chkPrefetch = new();
    private readonly NumericUpDown _numBlockKb = new();
    private readonly NumericUpDown _numRamMaxMb = new();
    private readonly NumericUpDown _numPromoteHits = new();
    private readonly NumericUpDown _numBackendConcurrency = new();

    private readonly CheckBox _chkValidateOnOpen = new();
    private readonly NumericUpDown _numValidateTtl = new();
    private readonly CheckBox _chkServeStale = new();

    private readonly ComboBox _cboLogLevel = new();
    private readonly TextBox _txtLogFile = new();
    private readonly NumericUpDown _numStatsInterval = new();

    private readonly TextBox _txtConfigPath = new();

    public AdvancedSettingsForm(CacheOptions source, string configPath)
    {
        _configPath = configPath;
        _options = Clone(source);
        _options.Normalize();

        Text = "高级设置";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 600);
        MinimumSize = new Size(700, 520);
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Font = new Font("Microsoft YaHei UI", 9F);

        BuildUi();
        LoadControlsFromOptions();
    }

    public CacheOptions Options
    {
        get
        {
            ApplyControlsToOptions();
            return _options;
        }
    }

    private void BuildUi()
    {
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(10, 5) };
        tabs.TabPages.Add(CreateCachePage());
        tabs.TabPages.Add(CreateConsistencyPage());
        tabs.TabPages.Add(CreateDiagnosticsPage());
        tabs.TabPages.Add(CreateConfigPage());
        Controls.Add(tabs);

        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Size = new Size(88, 32) };
        ok.Click += (_, _) => ApplyControlsToOptions();
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(88, 32) };
        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 10, 12, 10),
            WrapContents = false,
        };
        bottom.Controls.Add(ok);
        bottom.Controls.Add(cancel);
        Controls.Add(bottom);

        AcceptButton = ok;
        CancelButton = cancel;
    }

    private TabPage CreateCachePage()
    {
        var page = new TabPage { Text = "缓存策略", AutoScroll = true };
        var grid = CreateGrid();

        var prefetchRow = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _chkPrefetch.Text = "后台补全小文件缓存";
        _chkPrefetch.AutoSize = true;
        var advice = NewLabel("强烈建议", Color.FromArgb(0, 102, 204));
        advice.Font = new Font(Font, FontStyle.Bold);
        prefetchRow.Controls.Add(_chkPrefetch);
        prefetchRow.Controls.Add(advice);
        AddRow(grid, "小文件缓存：", prefetchRow,
            "开启后小文件首次打开即缓存；关闭后未读完整不会留下缓存。");

        ConfigureNumeric(_numBlockKb, 64, 8192, 64, 112);
        AddRow(grid, "块大小：", WithUnit(_numBlockKb, "KB"), "修改后旧块缓存会失效。");

        ConfigureNumeric(_numRamMaxMb, 0, 262144, 16, 112);
        AddRow(grid, "RAM 单文件上限：", WithUnit(_numRamMaxMb, "MB"), "超过该大小的小文件只进 SSD，不进 RAM。");

        ConfigureNumeric(_numPromoteHits, 0, 100, 1, 112);
        AddRow(grid, "热块提升阈值：", WithUnit(_numPromoteHits, "次"), "0 表示不提升到 RAM。");

        ConfigureNumeric(_numBackendConcurrency, 1, 32, 1, 112);
        AddRow(grid, "后端并发回源：", _numBackendConcurrency, "越大从 NAS 回源越快，但网络压力也越高。");

        page.Controls.Add(grid);
        return page;
    }

    private TabPage CreateConsistencyPage()
    {
        var page = new TabPage { Text = "一致性", AutoScroll = true };
        var grid = CreateGrid();

        _chkValidateOnOpen.Text = "打开文件时校验后端是否变化";
        _chkValidateOnOpen.AutoSize = true;
        AddRow(grid, "版本校验：", _chkValidateOnOpen);

        ConfigureNumeric(_numValidateTtl, 0, 86400, 10, 112);
        AddRow(grid, "校验 TTL：", WithUnit(_numValidateTtl, "秒"), "0 表示每次都校验。");

        _chkServeStale.Text = "NAS 暂时不可达时继续使用已有缓存";
        _chkServeStale.AutoSize = true;
        AddRow(grid, "离线读取：", _chkServeStale);

        page.Controls.Add(grid);
        return page;
    }

    private TabPage CreateDiagnosticsPage()
    {
        var page = new TabPage { Text = "日志诊断", AutoScroll = true };
        var grid = CreateGrid();

        _cboLogLevel.DropDownStyle = ComboBoxStyle.DropDownList;
        _cboLogLevel.Items.AddRange(new object[] { "Debug", "Info", "Warn", "Error" });
        _cboLogLevel.Width = 140;
        AddRow(grid, "日志级别：", _cboLogLevel);

        _txtLogFile.Width = 360;
        var logFileRow = FlowRow(_txtLogFile, new Button
        {
            Text = "浏览...",
            Size = new Size(64, 27),
        });
        logFileRow.Controls[1].Click += (_, _) => BrowseLogFile();
        AddRow(grid, "日志文件：", logFileRow, "留空使用缓存目录下的 logs\\nascache.log。");

        ConfigureNumeric(_numStatsInterval, 1, 3600, 1, 112);
        AddRow(grid, "统计刷新：", WithUnit(_numStatsInterval, "秒"), "统计信息刷新和落盘间隔。");

        page.Controls.Add(grid);
        return page;
    }

    private TabPage CreateConfigPage()
    {
        var page = new TabPage { Text = "配置管理", AutoScroll = true };
        var grid = CreateGrid();

        _txtConfigPath.Width = 500;
        _txtConfigPath.ReadOnly = true;
        _txtConfigPath.Text = _configPath;
        var configRow = FlowRow(_txtConfigPath, new Button
        {
            Text = "打开目录",
            Size = new Size(88, 27),
        });
        configRow.Controls[1].Click += (_, _) => OpenConfigDirectory();
        AddRow(grid, "GUI 配置：", configRow, "GUI 使用 ui-config.json；CLI 默认使用当前目录 nascache.json。");

        var import = new Button { Text = "从 CLI 配置导入...", Size = new Size(150, 30) };
        import.Click += (_, _) => ImportConfig();
        AddRow(grid, "导入：", import);

        var export = new Button { Text = "导出为 CLI 配置...", Size = new Size(150, 30) };
        export.Click += (_, _) => ExportConfig();
        AddRow(grid, "导出：", export);

        var reset = new Button { Text = "恢复默认值", Size = new Size(110, 30) };
        reset.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "恢复为默认值？尚未保存。", "恢复默认值",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                LoadControlsFromOptions(new CacheOptions());
        };
        AddRow(grid, "默认值：", reset);

        page.Controls.Add(grid);
        return page;
    }

    private void BrowseLogFile()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "日志文件 (*.log)|*.log|所有文件|*.*",
            FileName = string.IsNullOrWhiteSpace(_txtLogFile.Text) ? "nascache.log" : _txtLogFile.Text,
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) _txtLogFile.Text = dlg.FileName;
    }

    private void OpenConfigDirectory()
    {
        var dir = Path.GetDirectoryName(_configPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        try
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ImportConfig()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "JSON 配置 (*.json)|*.json|所有文件|*.*",
            FileName = "nascache.json",
            Title = "导入 CLI 配置",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var imported = CacheOptions.Load(dlg.FileName);
            _options = imported;
            LoadControlsFromOptions(_options);
            MessageBox.Show(this, "已导入，点击确定后生效。", "导入配置", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导入失败：" + ex.Message, "导入配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ExportConfig()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "JSON 配置 (*.json)|*.json|所有文件|*.*",
            FileName = "nascache.json",
            Title = "导出为 CLI 配置",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            ApplyControlsToOptions();
            _options.Save(dlg.FileName);
            MessageBox.Show(this, "已导出。", "导出配置", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void LoadControlsFromOptions() => LoadControlsFromOptions(_options);

    private void LoadControlsFromOptions(CacheOptions options)
    {
        _chkPrefetch.Checked = options.PrefetchOnOpen;
        SetNumeric(_numBlockKb, options.BlockSizeKb);
        SetNumeric(_numRamMaxMb, options.RamMaxFileSizeMb);
        SetNumeric(_numPromoteHits, options.RamChunkPromoteHits);
        SetNumeric(_numBackendConcurrency, options.BackendReadConcurrency);

        _chkValidateOnOpen.Checked = options.ValidateOnOpen;
        SetNumeric(_numValidateTtl, options.ValidateTtlSeconds);
        _chkServeStale.Checked = options.ServeStaleWhenBackendUnavailable;

        var level = string.IsNullOrWhiteSpace(options.LogLevel) ? "Info" : options.LogLevel;
        var levelIndex = _cboLogLevel.Items.IndexOf(level);
        _cboLogLevel.SelectedIndex = levelIndex >= 0 ? levelIndex : 1;
        _txtLogFile.Text = options.LogFile ?? string.Empty;
        SetNumeric(_numStatsInterval, options.StatsIntervalSeconds);
    }

    private void ApplyControlsToOptions()
    {
        _options.PrefetchOnOpen = _chkPrefetch.Checked;
        _options.BlockSizeKb = (int)_numBlockKb.Value;
        _options.RamMaxFileSizeMb = (int)_numRamMaxMb.Value;
        _options.RamChunkPromoteHits = (int)_numPromoteHits.Value;
        _options.BackendReadConcurrency = (int)_numBackendConcurrency.Value;

        _options.ValidateOnOpen = _chkValidateOnOpen.Checked;
        _options.ValidateTtlSeconds = (int)_numValidateTtl.Value;
        _options.ServeStaleWhenBackendUnavailable = _chkServeStale.Checked;

        _options.LogLevel = _cboLogLevel.Text;
        _options.LogFile = string.IsNullOrWhiteSpace(_txtLogFile.Text) ? null : _txtLogFile.Text.Trim();
        _options.StatsIntervalSeconds = (int)_numStatsInterval.Value;
        _options.Normalize();
    }

    private static TableLayoutPanel CreateGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(14, 12, 14, 12),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190F));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        return grid;
    }

    private static void AddRow(TableLayoutPanel grid, string labelText, Control control, string? hint = null)
    {
        var row = grid.RowCount;
        grid.RowCount += 1;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var label = NewLabel(labelText);
        control.Margin = new Padding(0, 4, 8, 4);
        grid.Controls.Add(label, 0, row);
        grid.Controls.Add(control, 1, row);

        if (string.IsNullOrWhiteSpace(hint)) return;

        row = grid.RowCount;
        grid.RowCount += 1;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var hintLabel = NewLabel(hint, Color.Gray);
        grid.Controls.Add(hintLabel, 0, row);
        grid.SetColumnSpan(hintLabel, 2);
    }

    private static FlowLayoutPanel FlowRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
        };
        foreach (var control in controls)
        {
            control.Margin = new Padding(0, 0, 8, 0);
            row.Controls.Add(control);
        }
        return row;
    }

    private static Control WithUnit(Control control, string unit)
    {
        return FlowRow(control, NewLabel(unit));
    }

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

    private static void ConfigureNumeric(NumericUpDown numeric, int min, int max, int increment, int width)
    {
        numeric.Minimum = min;
        numeric.Maximum = max;
        numeric.Increment = increment;
        numeric.Width = width;
    }

    private static void SetNumeric(NumericUpDown numeric, decimal value)
    {
        numeric.Value = Math.Min(Math.Max(value, numeric.Minimum), numeric.Maximum);
    }

    private static CacheOptions Clone(CacheOptions source)
    {
        var json = JsonSerializer.Serialize(source, CacheOptions.JsonOptions);
        return JsonSerializer.Deserialize<CacheOptions>(json, CacheOptions.JsonOptions) ?? new CacheOptions();
    }
}
