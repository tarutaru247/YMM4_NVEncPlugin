using System.Windows;
using System.Windows.Controls;

namespace NVEncVideoWriterPlugin;

internal sealed class NvencConfigView : UserControl
{
    private readonly ComboBox _codecComboBox;
    private readonly ComboBox _rateControlComboBox;
    private readonly TextBox _bitrateTextBox;
    private readonly ComboBox _qualityComboBox;
    private readonly CheckBox _hevcAsyncCheckBox;
    private readonly CheckBox _parallelRenderCheckBox;
    private readonly CheckBox _staticFrameSkipCheckBox;
    private readonly CheckBox _itemRenderCacheCheckBox;
    private readonly CheckBox _debugLogCheckBox;
    private readonly CheckBox _commandLineModeCheckBox;
    private readonly TextBox _commandLineTextBox;
    private readonly NvencPluginSettings _settings;

    public NvencConfigView(NvencPluginSettings settings)
    {
        _settings = settings;
        var panel = new StackPanel
        {
            Margin = new Thickness(8),
        };

        panel.Children.Add(new TextBlock
        {
            Text = "コーデック",
            Margin = new Thickness(0, 0, 0, 4),
        });

        _codecComboBox = new ComboBox
        {
            Margin = new Thickness(0, 0, 0, 12),
            ItemsSource = new[] { "H.264", "H.265 (HEVC)", "AV1" },
            SelectedIndex = _settings.Codec switch
            {
                NvencCodec.H265 => 1,
                NvencCodec.AV1 => 2,
                _ => 0,
            },
        };
        panel.Children.Add(_codecComboBox);

        _hevcAsyncCheckBox = new CheckBox
        {
            Content = "H.265 安定性重視（遅い）",
            IsChecked = !_settings.HevcAsync,
            IsEnabled = _settings.Codec == NvencCodec.H265,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _hevcAsyncCheckBox.Checked += (_, _) => _settings.HevcAsync = false;
        _hevcAsyncCheckBox.Unchecked += (_, _) => _settings.HevcAsync = true;
        panel.Children.Add(_hevcAsyncCheckBox);

        _codecComboBox.SelectionChanged += (_, _) =>
        {
            _settings.Codec = _codecComboBox.SelectedIndex switch
            {
                1 => NvencCodec.H265,
                2 => NvencCodec.AV1,
                _ => NvencCodec.H264,
            };
            _hevcAsyncCheckBox.IsEnabled = _settings.Codec == NvencCodec.H265;
            if (_settings.Codec != NvencCodec.H265)
            {
                return;
            }

            _settings.HevcAsync = !_hevcAsyncCheckBox.IsChecked.GetValueOrDefault(false);
        };

        _parallelRenderCheckBox = new CheckBox
        {
            Content = "高速モード（並列描画）を使用する",
            IsChecked = _settings.EnableParallelRender,
            ToolTip = "複数ワーカーで並列描画して高速化します。オフにすると従来の YMM4 標準描画方式を使用します。問題発生時は自動で通常方式に切り替わります。",
            Margin = new Thickness(0, 0, 0, 6),
        };
        panel.Children.Add(_parallelRenderCheckBox);

        _staticFrameSkipCheckBox = new CheckBox
        {
            Content = "静止フレームの描画をスキップする",
            IsChecked = _settings.EnableStaticFrameSkip,
            IsEnabled = _settings.EnableParallelRender,
            ToolTip = "前フレームと変化がないフレームの描画を省略し、直前フレームを再利用して高速化します。",
            Margin = new Thickness(18, 0, 0, 6),
        };
        _staticFrameSkipCheckBox.Checked += (_, _) => _settings.EnableStaticFrameSkip = true;
        _staticFrameSkipCheckBox.Unchecked += (_, _) => _settings.EnableStaticFrameSkip = false;
        panel.Children.Add(_staticFrameSkipCheckBox);

        _itemRenderCacheCheckBox = new CheckBox
        {
            Content = "アイテム描画キャッシュを使用する（わずかに描画差が出る場合あり）",
            IsChecked = _settings.EnableItemRenderCache,
            IsEnabled = _settings.EnableParallelRender,
            ToolTip = "静止している字幕・立ち絵・画像などのエフェクト描画結果を再利用して高速化します。標準出力と ±1 ピクセル程度のわずかな差が出る場合があります。",
            Margin = new Thickness(18, 0, 0, 12),
        };
        _itemRenderCacheCheckBox.Checked += (_, _) => _settings.EnableItemRenderCache = true;
        _itemRenderCacheCheckBox.Unchecked += (_, _) => _settings.EnableItemRenderCache = false;
        panel.Children.Add(_itemRenderCacheCheckBox);

        _parallelRenderCheckBox.Checked += (_, _) =>
        {
            _settings.EnableParallelRender = true;
            _staticFrameSkipCheckBox.IsEnabled = true;
            _itemRenderCacheCheckBox.IsEnabled = true;
        };
        _parallelRenderCheckBox.Unchecked += (_, _) =>
        {
            _settings.EnableParallelRender = false;
            _staticFrameSkipCheckBox.IsEnabled = false;
            _itemRenderCacheCheckBox.IsEnabled = false;
        };

        _debugLogCheckBox = new CheckBox
        {
            Content = "デバッグログを書き出す",
            IsChecked = _settings.EnableDebugLog,
            Margin = new Thickness(0, 0, 0, 12),
        };
        _debugLogCheckBox.Checked += (_, _) => _settings.EnableDebugLog = true;
        _debugLogCheckBox.Unchecked += (_, _) => _settings.EnableDebugLog = false;
        panel.Children.Add(_debugLogCheckBox);

        panel.Children.Add(new TextBlock
        {
            Text = "ビットレート方式",
            Margin = new Thickness(0, 0, 0, 4),
        });

        _rateControlComboBox = new ComboBox
        {
            Margin = new Thickness(0, 0, 0, 12),
            ItemsSource = new[] { "固定 (CBR)", "可変 (VBR)", "自動 (YouTube 推奨)" },
            SelectedIndex = _settings.RateControl switch
            {
                NvencRateControl.Variable => 1,
                NvencRateControl.YouTubeRecommended => 2,
                _ => 0,
            },
        };
        panel.Children.Add(_rateControlComboBox);

        panel.Children.Add(new TextBlock
        {
            Text = "出力品質",
            Margin = new Thickness(0, 0, 0, 4),
        });

        _qualityComboBox = new ComboBox
        {
            Margin = new Thickness(0, 0, 0, 12),
            ItemsSource = new[] { "高速", "標準", "高品質" },
            SelectedIndex = (int)_settings.Quality,
        };
        _qualityComboBox.SelectionChanged += (_, _) =>
        {
            _settings.Quality = (NvencQuality)Math.Clamp(_qualityComboBox.SelectedIndex, 0, 2);
        };
        panel.Children.Add(_qualityComboBox);

        panel.Children.Add(new TextBlock
        {
            Text = "ビットレート（kbps）",
            Margin = new Thickness(0, 0, 0, 4),
        });

        _bitrateTextBox = new TextBox
        {
            Text = _settings.BitrateKbps.ToString(),
            Margin = new Thickness(0, 0, 0, 8),
            IsEnabled = _settings.RateControl != NvencRateControl.YouTubeRecommended,
        };
        _rateControlComboBox.SelectionChanged += (_, _) =>
        {
            _settings.RateControl = _rateControlComboBox.SelectedIndex switch
            {
                1 => NvencRateControl.Variable,
                2 => NvencRateControl.YouTubeRecommended,
                _ => NvencRateControl.Fixed,
            };
            if (_settings.RateControl == NvencRateControl.YouTubeRecommended)
            {
                _bitrateTextBox.IsEnabled = false;
                return;
            }

            _bitrateTextBox.IsEnabled = true;
            _bitrateTextBox.Text = _settings.BitrateKbps.ToString();
        };
        _bitrateTextBox.TextChanged += (_, _) =>
        {
            if (int.TryParse(_bitrateTextBox.Text, out var value))
            {
                _settings.BitrateKbps = Math.Clamp(value, 100, 200000);
            }
        };
        panel.Children.Add(_bitrateTextBox);

        panel.Children.Add(new Separator
        {
            Margin = new Thickness(0, 8, 0, 12),
        });

        _commandLineModeCheckBox = new CheckBox
        {
            Content = "上級者向け: NVEncC コマンドライン指定モード",
            IsChecked = _settings.UseCommandLine,
            Margin = new Thickness(0, 0, 0, 6),
        };
        panel.Children.Add(_commandLineModeCheckBox);

        panel.Children.Add(new TextBlock
        {
            Text = "NVEncC 互換のエンコーダー設定・HDR10（10bit / 色空間 / メタデータ / --vpp-ngx-truehdr）・音声設定などを指定できます。入出力ファイル指定（-i / -o）は YMM4 が管理するため指定できません。省略した項目には上の設定値を使用します。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        });

        _commandLineTextBox = new TextBox
        {
            Text = _settings.CommandLine,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 72,
            IsEnabled = _settings.UseCommandLine,
            ToolTip = "例: -c hevc -u p7 --output-depth 10 --profile main10 --tier high --colormatrix bt2020nc --colorprim bt2020 --transfer smpte2084 --vpp-ngx-truehdr",
        };
        _commandLineTextBox.TextChanged += (_, _) => _settings.CommandLine = _commandLineTextBox.Text;
        panel.Children.Add(_commandLineTextBox);

        void UpdateCommandLineMode()
        {
            _settings.UseCommandLine = _commandLineModeCheckBox.IsChecked.GetValueOrDefault(false);
            _commandLineTextBox.IsEnabled = _settings.UseCommandLine;
            _codecComboBox.IsEnabled = !_settings.UseCommandLine;
            _rateControlComboBox.IsEnabled = !_settings.UseCommandLine;
            _qualityComboBox.IsEnabled = !_settings.UseCommandLine;
            _hevcAsyncCheckBox.IsEnabled = _settings.UseCommandLine || _settings.Codec == NvencCodec.H265;
            _bitrateTextBox.IsEnabled = !_settings.UseCommandLine &&
                _settings.RateControl != NvencRateControl.YouTubeRecommended;
        }

        _commandLineModeCheckBox.Checked += (_, _) => UpdateCommandLineMode();
        _commandLineModeCheckBox.Unchecked += (_, _) => UpdateCommandLineMode();
        UpdateCommandLineMode();

        Content = panel;
    }
}
