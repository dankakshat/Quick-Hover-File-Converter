using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ShiftConvert
{
    internal sealed class CompanionWindow : Window
    {
        private readonly string _baseDir;
        private readonly string _exePath;
        private readonly AppSettings _settings;
        private readonly WorkerClient _worker;
        private readonly RadialMenuWindow _radialMenu;
        private readonly ObservableCollection<ConversionHistoryItem> _history = new ObservableCollection<ConversionHistoryItem>();

        private readonly CheckBox _chkSubfolder;
        private readonly CheckBox _chkReveal;
        private readonly CheckBox _chkStartup;
        private readonly TextBlock _dropHint;
        private readonly ListBox _historyList;

        public bool AllowRealClose { get; set; }

        public CompanionWindow(
            string baseDir,
            string exePath,
            AppSettings settings,
            WorkerClient worker,
            RadialMenuWindow radialMenu)
        {
            _baseDir = baseDir;
            _exePath = exePath;
            _settings = settings;
            _worker = worker;
            _radialMenu = radialMenu;

            Title = "ShiftConvert";
            Width = 460;
            Height = 560;
            ResizeMode = ResizeMode.CanMinimize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.FromRgb(249, 247, 244));
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

            Grid root = new Grid { Margin = new Thickness(20) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Header
            StackPanel header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            StackPanel titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            Border badge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(Color.FromRgb(255, 72, 22)),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "⇧",
                    Foreground = Brushes.White,
                    FontSize = 18,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            StackPanel titles = new StackPanel();
            titles.Children.Add(new TextBlock
            {
                Text = "ShiftConvert",
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(24, 24, 28))
            });
            titles.Children.Add(new TextBlock
            {
                Text = "Hover or drag any file + tap Left Shift",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(105, 102, 98))
            });
            titleRow.Children.Add(badge);
            titleRow.Children.Add(titles);
            header.Children.Add(titleRow);
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            // Interactive Drop Zone (lets user test radial wheel right here too!)
            Border dropZone = new Border
            {
                Height = 112,
                CornerRadius = new CornerRadius(16),
                Background = new SolidColorBrush(Color.FromRgb(255, 253, 250)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(235, 195, 175)),
                BorderThickness = new Thickness(1.5),
                AllowDrop = true,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 0, 14)
            };
            StackPanel dzContent = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            dzContent.Children.Add(new TextBlock
            {
                Text = "Drop any file here (or click to browse)",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(230, 62, 16)),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            _dropHint = new TextBlock
            {
                Text = "Images, HEIC, AVIF, PDF, DOCX, Markdown, Video, Audio, CSV/JSON/YAML",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(120, 116, 112)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 5, 0, 0)
            };
            dzContent.Children.Add(_dropHint);
            dropZone.Child = dzContent;

            dropZone.DragEnter += delegate(object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    dropZone.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 72, 22));
                    dropZone.Background = new SolidColorBrush(Color.FromRgb(255, 244, 238));
                    e.Effects = DragDropEffects.Copy;
                    e.Handled = true;
                }
            };
            dropZone.DragLeave += delegate
            {
                dropZone.BorderBrush = new SolidColorBrush(Color.FromRgb(235, 195, 175));
                dropZone.Background = new SolidColorBrush(Color.FromRgb(255, 253, 250));
            };
            dropZone.Drop += delegate(object s, DragEventArgs e)
            {
                dropZone.BorderBrush = new SolidColorBrush(Color.FromRgb(235, 195, 175));
                dropZone.Background = new SolidColorBrush(Color.FromRgb(255, 253, 250));
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    OpenWheelForFiles(files);
                }
            };
            dropZone.MouseLeftButtonUp += delegate
            {
                Microsoft.Win32.OpenFileDialog dlg = new Microsoft.Win32.OpenFileDialog();
                dlg.Multiselect = true;
                dlg.Title = "Choose file(s) to convert";
                if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
                {
                    OpenWheelForFiles(dlg.FileNames);
                }
            };
            Grid.SetRow(dropZone, 1);
            root.Children.Add(dropZone);

            // Settings card
            Border settingsCard = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(232, 228, 222)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 14)
            };
            StackPanel spSettings = new StackPanel();
            _chkSubfolder = new CheckBox
            {
                Content = "Save converted files inside a 'Converted' subfolder",
                IsChecked = _settings.SaveInConvertedSubfolder,
                Margin = new Thickness(0, 3, 0, 5)
            };
            _chkSubfolder.Checked += delegate { _settings.SaveInConvertedSubfolder = true; _settings.Save(_baseDir); };
            _chkSubfolder.Unchecked += delegate { _settings.SaveInConvertedSubfolder = false; _settings.Save(_baseDir); };

            _chkReveal = new CheckBox
            {
                Content = "Reveal output file in File Explorer after conversion",
                IsChecked = _settings.RevealInExplorerAfterConvert,
                Margin = new Thickness(0, 2, 0, 5)
            };
            _chkReveal.Checked += delegate { _settings.RevealInExplorerAfterConvert = true; _settings.Save(_baseDir); };
            _chkReveal.Unchecked += delegate { _settings.RevealInExplorerAfterConvert = false; _settings.Save(_baseDir); };

            _chkStartup = new CheckBox
            {
                Content = "Launch quietly in tray when Windows starts",
                IsChecked = AppSettings.IsStartupEnabled(),
                Margin = new Thickness(0, 2, 0, 3)
            };
            _chkStartup.Checked += delegate { AppSettings.SetStartupEnabled(true, _exePath); };
            _chkStartup.Unchecked += delegate { AppSettings.SetStartupEnabled(false, _exePath); };

            spSettings.Children.Add(_chkSubfolder);
            spSettings.Children.Add(_chkReveal);
            spSettings.Children.Add(_chkStartup);
            settingsCard.Child = spSettings;
            Grid.SetRow(settingsCard, 2);
            root.Children.Add(settingsCard);

            // Recent conversions
            Border histCard = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(232, 228, 222)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12)
            };
            DockPanel histDock = new DockPanel();
            TextBlock histTitle = new TextBlock
            {
                Text = "Recent Conversions (click to reveal)",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(95, 92, 88)),
                Margin = new Thickness(2, 0, 0, 8)
            };
            DockPanel.SetDock(histTitle, Dock.Top);
            histDock.Children.Add(histTitle);

            _historyList = new ListBox
            {
                ItemsSource = _history,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            _historyList.MouseDoubleClick += delegate
            {
                ConversionHistoryItem item = _historyList.SelectedItem as ConversionHistoryItem;
                if (item != null && !string.IsNullOrEmpty(item.OutputPath))
                {
                    try
                    {
                        if (File.Exists(item.OutputPath))
                            Process.Start("explorer.exe", string.Format("/select,\"{0}\"", item.OutputPath));
                        else if (Directory.Exists(item.OutputPath))
                            Process.Start("explorer.exe", string.Format("\"{0}\"", item.OutputPath));
                    }
                    catch { }
                }
            };
            histDock.Children.Add(_historyList);
            histCard.Child = histDock;
            Grid.SetRow(histCard, 3);
            root.Children.Add(histCard);

            Content = root;

            Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (!AllowRealClose)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
        }

        public void SyncSettingsUI()
        {
            _chkSubfolder.IsChecked = _settings.SaveInConvertedSubfolder;
            _chkReveal.IsChecked = _settings.RevealInExplorerAfterConvert;
            _chkStartup.IsChecked = AppSettings.IsStartupEnabled();
        }

        public void AddHistory(ConversionHistoryItem item)
        {
            Dispatcher.BeginInvoke((Action)delegate
            {
                _history.Insert(0, item);
                while (_history.Count > 25) _history.RemoveAt(_history.Count - 1);
                // Replace with formatted string view if desired
            });
        }

        private void OpenWheelForFiles(string[] files)
        {
            try
            {
                InspectInfo info = _worker.Inspect(files);
                if (!info.Supported)
                {
                    _dropHint.Text = "That file type isn't supported yet.";
                    return;
                }
                NativeMethods.POINT pt;
                NativeMethods.GetCursorPos(out pt);
                _radialMenu.ShowMenu(pt, info, false, false);
                _radialMenu.SetSourcePaths(files, info);
            }
            catch { }
        }
    }
}
