using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VvvfSimulator.Data.TrainAudio;

namespace VvvfSimulator.GUI.TrainAudio
{
    /// <summary>
    /// Exports BVE motor sound tracks from the active VVVF and TrainAudio settings.
    /// </summary>
    public sealed class BveExportWindow : Window
    {
        private readonly TextBox wheelDiameter = Field("0.86");
        private readonly TextBox gearRatio = Field("6.0");
        private readonly TextBox polePairs;
        private readonly TextBox referenceHz = Field("50");
        private readonly TextBox maximumSpeed = Field("160");
        private readonly TextBox speedStep = Field("5");
        private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };

        public BveExportWindow(Window owner)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Title = "BVE5 / BVE6 モーター音書き出し";
            Width = 720;
            Height = 500;
            MinWidth = 620;
            MinHeight = 420;
            Background = SystemColors.WindowBrush;
            polePairs = Field(Data.TrainAudio.Manager.Current.MotorSpec.Np.ToString(CultureInfo.InvariantCulture));

            var root = new DockPanel { Margin = new Thickness(16) };
            var intro = new TextBlock
            {
                Text = "現在のTrain Audioの歯車音設定と、VVVF設定の力行・回生パターンからBVE用のWAVトラックと4種類の速度テーブルを生成します。WAV解析で読み込んだ録音ファイルは使用しません。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(intro, Dock.Top);
            root.Children.Add(intro);

            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var export = new Button { Content = "BVE5 / BVE6 を書き出す", Padding = new Thickness(12, 7, 12, 7), IsDefault = true };
            export.Click += (_, _) => Export();
            var close = new Button { Content = "閉じる", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            close.Click += (_, _) => Close();
            footer.Children.Add(export);
            footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = "車両・テーブル設定", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
            AddField(content, "車輪径 (m)", wheelDiameter);
            AddField(content, "歯車比（モーター回転 / 車軸回転）", gearRatio);
            AddField(content, "モーター極対数", polePairs);
            AddField(content, "基準電気周波数 (Hz)", referenceHz);
            AddField(content, "最大速度 (km/h)", maximumSpeed);
            AddField(content, "速度刻み (km/h)", speedStep);
            content.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 8) });
            int powerCount = Data.Vvvf.Manager.Current.AcceleratePattern.Count;
            int brakeCount = Data.Vvvf.Manager.Current.BrakingPattern.Count;
            int gearCount = Data.TrainAudio.Manager.Current.GearSound.Count;
            status.Text = "現在の出力対象: 歯車音 " + gearCount + " 件 / 力行パターン " + powerCount +
                " 件 / 回生パターン " + brakeCount + " 件";
            status.Margin = new Thickness(0, 4, 0, 8);
            content.Children.Add(status);
            root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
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

        private void Export()
        {
            var dialog = new SaveFileDialog
            {
                Title = "出力先フォルダー名を指定",
                FileName = "BVE_MotorNoise_Export",
                Filter = "出力先指定 (*.*)|*.*",
                AddExtension = false,
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                var options = new BveMotorNoiseExporter.ExportOptions(
                    Number(wheelDiameter, "車輪径"),
                    Number(gearRatio, "歯車比"),
                    Number(polePairs, "極対数"),
                    Number(referenceHz, "基準電気周波数"),
                    Number(maximumSpeed, "最大速度"),
                    Number(speedStep, "速度刻み"));

                string destination = dialog.FileName;
                BveMotorNoiseExporter.Export(Data.Vvvf.Manager.Current,
                    Data.TrainAudio.Manager.Current, destination, options);
                status.Text = "書き出し完了: " + destination;
                MessageBox.Show(this,
                    "BVE5 / BVE6 のWAVトラック、MotorNoise.txt、Power/Brakeの周波数・音量CSVを出力しました。Vehicle_Integration.txtを既存の車両ファイルへ統合してください。",
                    "出力完了", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                status.Text = "出力エラー: " + ex.Message;
                MessageBox.Show(this, ex.ToString(), "BVE出力エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}