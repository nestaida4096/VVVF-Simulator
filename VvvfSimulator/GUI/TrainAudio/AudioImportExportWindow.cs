using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VvvfSimulator.Data.TrainAudio;

namespace VvvfSimulator.GUI.TrainAudio
{
    /// <summary>
    /// Imports a running-sound WAV, proposes editable gear harmonics, and exports
    /// BVE5/BVE6 motor-noise tables.
    /// </summary>
    public sealed class AudioImportExportWindow : Window
    {
        private readonly TextBox referenceHz = Field("50");
        private readonly TextBox wheelDiameter = Field("0.86");
        private readonly TextBox gearRatio = Field("6.0");
        private readonly TextBox polePairs;
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
        private AudioImportAnalysis.AudioInfo? analysis;

        public AudioImportExportWindow(Window owner)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Title = "走行音 WAV 解析 / BVE5・BVE6 出力";
            Width = 760;
            Height = 560;
            MinWidth = 640;
            MinHeight = 440;
            Background = SystemColors.WindowBrush;
            polePairs = Field(Data.TrainAudio.Manager.Current.MotorSpec.Np.ToString(CultureInfo.InvariantCulture));

            var root = new DockPanel { Margin = new Thickness(16) };
            var intro = new TextBlock
            {
                Text = "走行音 WAV をスペクトル解析し、ピークをギア音高調波候補として現在のTrain Audio設定へ反映します。歯数や回転数は音声だけでは一意に決まらないため、基準周波数で校正してください。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(intro, Dock.Top);
            root.Children.Add(intro);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var apply = new Button { Content = "ギア高調波候補を設定へ反映", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
            apply.Click += (_, _) => ApplyCandidates();
            var export = new Button { Content = "BVE5 / BVE6 へ出力", Padding = new Thickness(12, 7, 12, 7), IsDefault = true };
            export.Click += (_, _) => Export();
            var close = new Button { Content = "閉じる", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            close.Click += (_, _) => Close();
            footer.Children.Add(apply);
            footer.Children.Add(export);
            footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var content = new StackPanel();
            var import = new Button { Content = "WAV ファイルを選択して解析", Padding = new Thickness(10, 7, 10, 7), HorizontalAlignment = HorizontalAlignment.Left };
            import.Click += (_, _) => ImportAndAnalyze();
            content.Children.Add(import);
            content.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 8) });
            content.Children.Add(new TextBlock { Text = "解析・出力パラメーター", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
            AddField(content, "録音に対応する基準周波数 (Hz)", referenceHz);
            AddField(content, "車輪径 (m)", wheelDiameter);
            AddField(content, "歯車比（モーター回転 / 車軸回転）", gearRatio);
            AddField(content, "モーター極対数", polePairs);
            content.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 8) });
            status.Text = "未解析です。WAVを読み込んでください。";
            status.Margin = new Thickness(0, 4, 0, 8);
            content.Children.Add(status);
            var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            root.Children.Add(scroll);
            Content = root;
        }

        private static TextBox Field(string value) => new()
        {
            Text = value,
            MinWidth = 120,
            Padding = new Thickness(5),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        private static void AddField(Panel panel, string label, TextBox field)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            Grid.SetColumn(text, 0);
            Grid.SetColumn(field, 1);
            row.Children.Add(text);
            row.Children.Add(field);
            panel.Children.Add(row);
        }

        private static double Number(TextBox field, string name)
        {
            if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value) || value <= 0)
                throw new InvalidDataException(name + " は0より大きい有限数で入力してください。");
            return value;
        }

        private void ImportAndAnalyze()
        {
            var dialog = new OpenFileDialog
            {
                Title = "走行音 WAV を選択",
                Filter = "WAV 音声 (*.wav)|*.wav",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                analysis = AudioImportAnalysis.Analyze(dialog.FileName);
                status.Text = $"解析ファイル: {analysis.FilePath}\n" +
                    $"サンプルレート: {analysis.SampleRate:N0} Hz / チャンネル: {analysis.Channels} / 長さ: {analysis.DurationSeconds:N2} s\n" +
                    $"ピーク: {analysis.Peak:F4} / RMS: {analysis.Rms:F4}\n" +
                    "検出ピーク (Hz / 相対レベル):\n" +
                    string.Join("\n", analysis.Peaks.Select(p => $"{p.FrequencyHz,9:F1} Hz / {p.RelativeLevel:P1}"));
            }
            catch (Exception ex)
            {
                analysis = null;
                status.Text = "解析エラー: " + ex.Message;
                MessageBox.Show(this, ex.ToString(), "WAV解析エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ApplyCandidates()
        {
            if (analysis == null)
            {
                MessageBox.Show(this, "先にWAVファイルを解析してください。", "未解析", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                int count = AudioImportAnalysis.ApplyGearCandidates(
                    Data.TrainAudio.Manager.Current, analysis, Number(referenceHz, "基準周波数"));
                status.Text += $"\n設定反映: GearSound に {count} 件の候補を追加しました。既存のGearSoundは候補で置き換えられています。";
                MessageBox.Show(this, $"{count}件のギア高調波候補を現在の設定に反映しました。必要に応じてGear設定画面で調整し、YAMLを保存してください。",
                    "反映完了", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.ToString(), "設定反映エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Export()
        {
            if (analysis == null)
            {
                MessageBox.Show(this, "先にWAVファイルを解析してください。", "未解析", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new SaveFileDialog
            {
                Title = "出力先フォルダー名を指定（ファイルは作成されません）",
                FileName = "BVE_MotorNoise_Export",
                Filter = "出力先指定 (*.*)|*.*",
                AddExtension = false,
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                string root = dialog.FileName;
                var options = new BveMotorNoiseExporter.ExportOptions(
                    Number(wheelDiameter, "車輪径"),
                    Number(gearRatio, "歯車比"),
                    Number(polePairs, "極対数"),
                    Number(referenceHz, "基準周波数"));
                BveMotorNoiseExporter.Export(analysis.FilePath, root, options);
                status.Text += $"\nBVE5 / BVE6 出力先: {root}";
                MessageBox.Show(this, "BVE5 / BVE6 のMotorNoiseフォルダーを出力しました。Vehicle_MotorNoise_Line.txtの行を既存の車両ファイルへ統合してください。",
                    "出力完了", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.ToString(), "BVE出力エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}