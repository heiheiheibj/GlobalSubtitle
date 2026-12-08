using GlobalSubtitle.Core.Models;

namespace GlobalSubtitle.App.UI;

/// <summary>Lightweight settings panel: audio device, language, model, Ollama, subtitle style, topmost.</summary>
public sealed class SettingsForm : Form
{
    private readonly GlobalSubtitleOptions _options;
    private readonly ComboBox _languageBox = new();
    private readonly ComboBox _modelBox = new();
    private readonly ComboBox _displayModeBox = new();
    private readonly TextBox _ollamaEndpoint = new();
    private readonly TextBox _ollamaModel = new();
    private readonly NumericUpDown _fontSize = new();
    private readonly NumericUpDown _displayMs = new();
    private readonly TrackBar _opacity = new();
    private readonly CheckBox _showSourceFirst = new();
    private readonly CheckBox _forceTopmost = new();
    private readonly CheckBox _tripleCtrlToggle = new();
    private readonly ComboBox _moveKeyBox = new();
    private readonly ComboBox _langKeyBox = new();
    private readonly ComboBox _modeKeyBox = new();
    private readonly Button _saveButton = new();
    private readonly Button _testButton = new();
    private readonly Label _statusLabel = new();

    public event Action? Saved;

    public SettingsForm(GlobalSubtitleOptions options)
    {
        _options = options;
        Text = "GlobalSubtitle 设置";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 470);
        TopMost = false;

        var layout = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            Padding = new Padding(16),
            WrapContents = false,
            AutoScroll = true
        };

        layout.Controls.Add(MakeLabel("识别语言（强制指定，不做自动检测）"));
        _languageBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _languageBox.Width = 200;
        var languages = new (string code, string display)[] { ("zh", "中文（直接显示）"), ("en", "英文"), ("ja", "日语"), ("ko", "韩语"), ("yue", "粤语（尝试识别）") };
        var normalized = GlobalSubtitleOptions.NormalizeLanguage(_options.Speech.Language);
        var selectedIndex = 0;
        for (int i = 0; i < languages.Length; i++)
        {
            _languageBox.Items.Add(languages[i]);
            if (languages[i].code == normalized)
                selectedIndex = i;
        }
        _languageBox.SelectedIndex = selectedIndex;
        layout.Controls.Add(_languageBox);

        layout.Controls.Add(MakeLabel("Whisper 模型（随包 base/small；medium 需自放到 Models 目录）"));
        _modelBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _modelBox.Width = 200;
        _modelBox.Items.Add("base");
        _modelBox.Items.Add("small");
        _modelBox.SelectedIndex = _options.Speech.ModelName == "base" ? 0 : 1;
        layout.Controls.Add(_modelBox);

        layout.Controls.Add(MakeLabel("显示模式"));
        _displayModeBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _displayModeBox.Width = 300;
        var displayModes = new (string mode, string label)[]
        {
            ("translation-only", "只显示译文（中文）"),
            ("bilingual", "双语显示（原文+中文两行）"),
            ("source-only", "只显示原文")
        };
        var selectedDisplay = 0;
        for (int i = 0; i < displayModes.Length; i++)
        {
            _displayModeBox.Items.Add(displayModes[i]);
            if (displayModes[i].mode == _options.Subtitle.DisplayMode)
                selectedDisplay = i;
        }
        _displayModeBox.SelectedIndex = selectedDisplay;
        layout.Controls.Add(_displayModeBox);

        layout.Controls.Add(MakeLabel("Ollama Endpoint"));
        _ollamaEndpoint.Width = 400;
        _ollamaEndpoint.Text = _options.Translation.Endpoint;
        layout.Controls.Add(_ollamaEndpoint);

        layout.Controls.Add(MakeLabel("翻译模型（如 hy-mt3 / qwen2.5:7b）"));
        _ollamaModel.Width = 200;
        _ollamaModel.Text = _options.Translation.Model;
        layout.Controls.Add(_ollamaModel);

        layout.Controls.Add(MakeLabel("字幕字号 / 显示时长(ms)"));
        var row1 = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _fontSize.Minimum = 14; _fontSize.Maximum = 72; _fontSize.Value = _options.Subtitle.FontSize;
        _displayMs.Minimum = 1000; _displayMs.Maximum = 15000; _displayMs.Value = _options.Subtitle.DisplayMs;
        row1.Controls.Add(_fontSize); row1.Controls.Add(_displayMs);
        layout.Controls.Add(row1);

        layout.Controls.Add(MakeLabel($"字幕背景不透明度：{_options.Subtitle.BackgroundOpacity:0.00}"));
        _opacity.Minimum = 20; _opacity.Maximum = 95;
        _opacity.Value = (int)(_options.Subtitle.BackgroundOpacity * 100);
        _opacity.Width = 400;
        _opacity.Scroll += (_, _) => layout.Controls[^1].Text = $"字幕背景不透明度：{_opacity.Value / 100d:0.00}";
        layout.Controls.Add(_opacity);

        _showSourceFirst.Text = "翻译完成前先显示识别原文";
        _showSourceFirst.Checked = _options.Translation.ShowSourceBeforeTranslation;
        layout.Controls.Add(_showSourceFirst);

        _forceTopmost.Text = "强制置顶（定时 SetWindowPos 兜底）";
        _forceTopmost.Checked = _options.Subtitle.ForceTopmost;
        layout.Controls.Add(_forceTopmost);

        layout.Controls.Add(MakeLabel("热键：三连左 Ctrl = 显示/停止字幕"));
        _tripleCtrlToggle.Text = "启用三连 Ctrl 切换字幕启停";
        _tripleCtrlToggle.Checked = _options.Hotkeys.EnableTripleCtrlToggle;
        layout.Controls.Add(_tripleCtrlToggle);

        layout.Controls.Add(MakeLabel("Ctrl+Alt+Shift+? 热键字母（拖动 / 语言 / 模式）"));
        var keyRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        var letters = Enumerable.Range('A', 26).Select(i => ((char)i).ToString()).ToArray();
        foreach (var box in new[] { _moveKeyBox, _langKeyBox, _modeKeyBox })
        {
            box.DropDownStyle = ComboBoxStyle.DropDownList;
            box.Width = 60;
            foreach (var l in letters)
                box.Items.Add(l);
            keyRow.Controls.Add(box);
        }
        _moveKeyBox.SelectedItem = _options.Hotkeys.MoveSubtitleKey;
        _langKeyBox.SelectedItem = _options.Hotkeys.CycleLanguageKey;
        _modeKeyBox.SelectedItem = _options.Hotkeys.CycleDisplayModeKey;
        layout.Controls.Add(keyRow);

        var rowBtn = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        _saveButton.Text = "保存";
        _saveButton.Click += (_, _) => Save();
        _testButton.Text = "测试 Ollama 连接";
        _testButton.Click += async (_, _) => await TestOllamaAsync().ConfigureAwait(false);
        rowBtn.Controls.Add(_saveButton); rowBtn.Controls.Add(_testButton);
        layout.Controls.Add(rowBtn);

        _statusLabel.ForeColor = Color.Gray;
        _statusLabel.AutoSize = true;
        layout.Controls.Add(_statusLabel);

        Controls.Add(layout);
    }

    private static Label MakeLabel(string text) => new() { Text = text, AutoSize = true };

    private void Save()
    {
        var langSel = (ValueTuple<string, string>)_languageBox.SelectedItem!;
        _options.Speech.Language = langSel.Item1;
        _options.Speech.ModelName = (string)_modelBox.SelectedItem!;
        _options.Subtitle.DisplayMode = ((ValueTuple<string, string>)_displayModeBox.SelectedItem!).Item1;
        _options.Translation.Endpoint = _ollamaEndpoint.Text.Trim();
        _options.Translation.Model = _ollamaModel.Text.Trim();
        _options.Subtitle.FontSize = (int)_fontSize.Value;
        _options.Subtitle.DisplayMs = (int)_displayMs.Value;
        _options.Subtitle.BackgroundOpacity = _opacity.Value / 100d;
        _options.Translation.ShowSourceBeforeTranslation = _showSourceFirst.Checked;
        _options.Subtitle.ForceTopmost = _forceTopmost.Checked;
        _options.Hotkeys.EnableTripleCtrlToggle = _tripleCtrlToggle.Checked;
        _options.Hotkeys.MoveSubtitleKey = (string)_moveKeyBox.SelectedItem!;
        _options.Hotkeys.CycleLanguageKey = (string)_langKeyBox.SelectedItem!;
        _options.Hotkeys.CycleDisplayModeKey = (string)_modeKeyBox.SelectedItem!;
        Saved?.Invoke();
        _statusLabel.Text = "已保存";
        Close();
    }

    private async Task TestOllamaAsync()
    {
        _statusLabel.Text = "测试中...";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var baseUri = new Uri(_ollamaEndpoint.Text.Trim());
            var tags = await http.GetStringAsync(new Uri(baseUri, "/api/tags")).ConfigureAwait(false);
            var model = _ollamaModel.Text.Trim();
            var installed = tags.Contains(model, StringComparison.OrdinalIgnoreCase);
            _uiPost(() => _statusLabel.Text = installed
                ? $"连接成功，模型 {model} 已安装"
                : $"连接成功，但模型 {model} 未安装（请运行 ollama pull {model}）");
        }
        catch (Exception ex)
        {
            _uiPost(() => _statusLabel.Text = $"连接失败：{ex.Message}");
        }
    }

    private void _uiPost(Action action) =>
        BeginInvoke(action);
}
