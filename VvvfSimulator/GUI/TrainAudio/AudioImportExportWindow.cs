using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VvvfSimulator.GUI.TrainAudio
{
    /// <summary>Separates persistent motor harmonic families from running noise candidates.</summary>
    public sealed class AudioImportExportWindow : Window
    {
        private readonly TextBox referenceHz = Field("50");
        private readonly TextBox confidence = Field("0.35");
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
        private readonly TextBox details = new()
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 220, FontFamily = new FontFamily("Consolas")
        };
        private Data.TrainAudio.MotorHarmonicAnalyzer.AnalysisResult? analysis;

        public AudioImportExportWindow(Window owner)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Title = "走行音 WAV 解析 - 電動機倍音抽出";
            Width = 820; Height = 680; MinWidth = 680; MinHeight = 520;
            Background = SystemColors.WindowBrush;

            var root = new DockPanel { Margin = new Thickness(16) };
            var intro = new TextBlock
            {
                Text = "WAVの時間周波数変化を追跡し、複数フレームで持続する倍音系列を電動機音候補として抽出します。転動音・衝撃音・広帯域ノイズは持続性と倍音系列の条件で除外します。単一チャンネルの音声だけでは音源を完全に識別できないため、信頼度を確認してから登録してください。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(intro, Dock.Top); root.Children.Add(intro);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var apply = new Button { Content = "電動機倍音をHarmonicSoundへ登録", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
            apply.Click += (_, _) => ApplyCandidates();
            var close = new Button { Content = "閉じる", Padding = new Thickness(12, 7, 12, 7), IsCancel = true };
            close.Click += (_, _) => Close();
            footer.Children.Add(apply); footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

            var content = new StackPanel();
            var import = new Button { Content = "WAV ファイルを選択して解析", Padding = new Thickness(10, 7, 10, 7), HorizontalAlignment = HorizontalAlignment.Left };
            import.Click += (_, _) => ImportAndAnalyze();
            content.Children.Add(import);
            content.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 8) });
            content.Children.Add(new TextBlock { Text = "解析・登録パラメーター", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
            AddField(content, "基準電動機周波数 (Hz)", referenceHz);
            AddField(content, "登録する最低信頼度 (0～1)", confidence);
            content.Children.Add(new TextBlock
            {
                Text = "検出対象はGearSoundではなくHarmonicSoundです。既存のHarmonicSoundは登録時に置き換えます。自動登録振幅の上限は0.01です。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8)
            });
            status.Text = "未解析です。WAVを読み込んでください。";
            status.Margin = new Thickness(0, 4, 0, 8);
            content.Children.Add(status);
            content.Children.Add(details);
            var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            root.Children.Add(scroll); Content = root;
        }

        private static TextBox Field(string value) => new()
        {
            Text = value, MinWidth = 120, Padding = new Thickness(5),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        private static void AddField(Panel panel, string label, TextBox field)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            Grid.SetColumn(text, 0); Grid.SetColumn(field, 1);
            row.Children.Add(text); row.Children.Add(field); panel.Children.Add(row);
        }

        private static double Number(TextBox field, string name, double minimum, double maximum)
        {
            if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value) || value < minimum || value > maximum)
                throw new InvalidDataException($"{name} は {minimum}～{maximum} の範囲で入力してください。");
            return value;
        }

        private void ImportAndAnalyze()
        {
            var dialog = new OpenFileDialog { Title = "走行音 WAV を選択", Filter = "WAV 音声 (*.wav)|*.wav", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                status.Text = "解析中...";
                details.Clear();
                analysis = Data.TrainAudio.MotorHarmonicAnalyzer.Analyze(dialog.FileName);
                status.Text = $"解析ファイル: {analysis.FilePath}\n" +
                    $"サンプルレート: {analysis.SampleRate:N0} Hz / チャンネル: {analysis.Channels} / 長さ: {analysis.DurationSeconds:N2} s\n" +
                    $"ピーク: {analysis.Peak:F4} / RMS: {analysis.Rms:F4}\n" +
                    $"推定基本周波数: {analysis.EstimatedFundamentalHz:F2} Hz / 安定度: {analysis.FundamentalStability:P1}\n" +
                    $"追跡フレーム: {analysis.AnalyzedFrames} / 除外フレーム: {analysis.RejectedFrameCount}";
                var builder = new StringBuilder();
                builder.AppendLine("次数 | 周波数(Hz) | 相対レベル | 信頼度 | フレーム被覆率");
                builder.AppendLine("-----+------------+------------+--------+--------------");
                foreach (var item in analysis.Candidates)
                    builder.AppendLine($"{item.Order,4} | {item.FrequencyHz,10:F2} | {item.RelativeLevel,10:P1} | {item.Confidence,6:P1} | {item.FrameCoverage,12:P1}");
                if (analysis.Candidates.Count == 0) builder.AppendLine("条件を満たす倍音系列はありません。");
                details.Text = builder.ToString();
            }
            catch (Exception ex)
            {
                analysis = null;
                status.Text = "解析エラー: " + ex.Message;
                details.Text = ex.ToString();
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
                int count = Data.TrainAudio.MotorHarmonicAnalyzer.ApplyCandidates(
                    Data.TrainAudio.Manager.Current, analysis,
                    Number(referenceHz, "基準電動機周波数", 1, 2000),
                    Number(confidence, "最低信頼度", 0, 1));
                status.Text += $"\n登録結果: HarmonicSound に {count} 件を登録しました。GearSoundは変更していません。";
                MessageBox.Show(this, $"{count}件の電動機倍音候補をHarmonicSoundへ登録しました。Train Audio設定を確認してYAMLを保存してください。",
                    "登録完了", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.ToString(), "設定反映エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}