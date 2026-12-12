using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskHub;

// Every control applies and saves at once.
public partial class SettingsWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static SettingsWindow? open;
    readonly List<(string Key, CheckBox Box)> showBoxes = [];
    readonly bool ready;
    int currentTab;

    public static void Open() => Open(0);

    public static void Open(int tab)
    {
        open ??= new SettingsWindow();
        open.SwitchTab(Math.Clamp(tab, 0, 4));
        open.Show();
        open.WindowState = WindowState.Normal;
        open.Activate();
    }

    SettingsWindow()
    {
        InitializeComponent();
        var s = Settings.Current;
        foreach (var (key, name) in Settings.Optional)
        {
            var box = new CheckBox { Content = name, IsChecked = !s.Hidden.Contains(key), Margin = new Thickness(0, 6, 0, 0) };
            box.Click += (_, _) =>
            {
                if (!s.SetVisible(key, box.IsChecked == true))
                {
                    box.IsChecked = true;
                    Message.Text = "至少要留一個小工具，否則打不開設定。";
                    return;
                }
                Changed();
            };
            showBoxes.Add((key, box));
            ShowList.Children.Add(box);
        }

        // 外觀
        ThemeBox.ItemsSource = Theme.Names;
        ThemeBox.SelectedItem = s.ThemeName;
        OpacitySlider.Value = s.Opacity;
        OpacityPercent.Text = $"{Math.Round(s.Opacity * 100)}%";
        UpdatePresetButtons(s.Opacity);
        SelectComboByContent(CornerBox, s.CornerOverride);
        SelectComboByTag(FontScaleBox, s.FontScale.ToString("0.##", CultureInfo.InvariantCulture));

        // 排版與月曆
        AdjustBox.IsChecked = !s.Locked;
        FirstDayBox.SelectedIndex = Math.Clamp(s.FirstDayMode, 0, 2);

        // 每日與待辦
        var goals = Enumerable.Range(4, 13).Select(i => i * 250).ToList(); // 1000 – 4000 ml
        if (!goals.Contains(s.WaterGoalMl)) goals.Add(s.WaterGoalMl);
        GoalBox.ItemsSource = goals;
        GoalBox.SelectedItem = s.WaterGoalMl;
        SelectComboByTag(ReminderBox, s.ReminderMinutes.ToString(CultureInfo.InvariantCulture));
        SelectComboByTag(DoneLimitBox, s.DoneLimit.ToString(CultureInfo.InvariantCulture));
        ConfirmDeleteBox.IsChecked = s.ConfirmDelete;

        // Google 日曆
        GoogleClientIdBox.Text = s.GoogleClientId;
        GoogleClientSecretBox.Text = s.GoogleClientSecret;
        GoogleSyncTodoBox.IsChecked = s.GoogleSyncTodo;
        GoogleShowEventsBox.IsChecked = s.GoogleShowEvents;
        GoogleCalendarService.StateChanged += OnGoogleStateChanged;
        RefreshGoogleUi();
        if (GoogleCalendarService.IsConnected)
            _ = LoadGoogleCalendarsAsync();

        // 系統
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            StartupBox.IsChecked = run?.GetValue("DeskHub") != null;

        SwitchTab(0);
        Closed += (_, _) =>
        {
            GoogleCalendarService.StateChanged -= OnGoogleStateChanged;
            open = null;
        };
        SourceInitialized += (_, _) => NativeBackdrop.ApplyTitleBarTheme(this);
        Activated += (_, _) => SyncFromSettings();
        ready = true;
    }

    static void SelectComboByContent(ComboBox box, string content)
    {
        for (int i = 0; i < box.Items.Count; i++)
            if (box.Items[i] is ComboBoxItem item && (string)item.Content == content)
            {
                box.SelectedIndex = i;
                return;
            }
        box.SelectedIndex = 0;
    }

    static void SelectComboByTag(ComboBox box, string tag)
    {
        for (int i = 0; i < box.Items.Count; i++)
            if (box.Items[i] is ComboBoxItem item && (string)item.Tag == tag)
            {
                box.SelectedIndex = i;
                return;
            }
        box.SelectedIndex = 0;
    }

    void TabClick(object sender, RoutedEventArgs e)
    {
        SwitchTab(int.Parse((string)((FrameworkElement)sender).Tag));
    }

    void SwitchTab(int index)
    {
        currentTab = index;
        Page0.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        Page1.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        Page2.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        Page3.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        Page4.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;

        StyleTab(Tab0, index == 0);
        StyleTab(Tab1, index == 1);
        StyleTab(Tab2, index == 2);
        StyleTab(Tab3, index == 3);
        StyleTab(Tab4, index == 4);
    }

    static void StyleTab(Button btn, bool active)
    {
        if (active)
            btn.SetResourceReference(Button.BackgroundProperty, "SurfaceLowest");
        else
            btn.Background = Brushes.Transparent;
        btn.SetResourceReference(Button.ForegroundProperty, active ? "Accent" : "Subtle");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void UpdatePresetButtons(double opacity)
    {
        StylePreset(PresetSoftBtn, Math.Abs(opacity - 0.90) < 0.04);
        StylePreset(PresetStdBtn, Math.Abs(opacity - 0.72) < 0.04);
        StylePreset(PresetClearBtn, Math.Abs(opacity - 0.50) < 0.04);
    }

    static void StylePreset(Button btn, bool active)
    {
        btn.SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "InputBg");
        btn.SetResourceReference(Button.ForegroundProperty, active ? "AccentText" : "Subtle");
        btn.SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "OutlineVariant");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void SyncFromSettings()
    {
        var s = Settings.Current;
        foreach (var (key, box) in showBoxes) box.IsChecked = !s.Hidden.Contains(key);
        AdjustBox.IsChecked = !s.Locked;
        GoalBox.SelectedItem = s.WaterGoalMl;
        StyleTab(Tab0, currentTab == 0);
        StyleTab(Tab1, currentTab == 1);
        StyleTab(Tab2, currentTab == 2);
        StyleTab(Tab3, currentTab == 3);
        StyleTab(Tab4, currentTab == 4);
    }

    static App App => (App)Application.Current;

    void Changed()
    {
        Message.Text = "";
        Settings.Current.Save();
        App.ApplySettings();
        NativeBackdrop.ApplyTitleBarTheme(this);
        SyncFromSettings();
    }

    void AdjustClick(object sender, RoutedEventArgs e)
    {
        Settings.Current.Locked = AdjustBox.IsChecked != true;
        if (Settings.Current.Locked) App.RememberPlacements();
        Changed();
    }

    void ResetClick(object sender, RoutedEventArgs e) => App.ResetPlacements();

    void ThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || ThemeBox.SelectedItem is not string theme) return;
        Settings.Current.ThemeName = theme;
        Settings.Current.LightTheme = true;
        Changed();
    }

    void CornerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || CornerBox.SelectedItem is not ComboBoxItem item) return;
        Settings.Current.CornerOverride = (string)item.Content;
        Changed();
    }

    void FontScaleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || FontScaleBox.SelectedItem is not ComboBoxItem item) return;
        if (double.TryParse((string)item.Tag, CultureInfo.InvariantCulture, out var scale))
        {
            Settings.Current.FontScale = scale;
            Changed();
        }
    }

    void PresetOpacityClick(object sender, RoutedEventArgs e)
    {
        if (double.TryParse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture, out var val))
            OpacitySlider.Value = val;
    }

    void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        OpacityPercent.Text = $"{Math.Round(e.NewValue * 100)}%";
        UpdatePresetButtons(e.NewValue);
        if (!ready) return;
        Settings.Current.Opacity = e.NewValue;
        Settings.Current.Save();
        Theme.Apply();
    }

    void FirstDayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || FirstDayBox.SelectedIndex < 0) return;
        Settings.Current.FirstDayMode = FirstDayBox.SelectedIndex;
        Changed();
    }

    void GoalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || GoalBox.SelectedItem is not int goal) return;
        Settings.Current.WaterGoalMl = goal;
        if (Settings.Current.DailyMetrics.FirstOrDefault(m => m.Id == "water") is { } water)
            water.Goal = goal;
        Changed();
    }

    void OpenDailyConfigClick(object sender, RoutedEventArgs e)
    {
        new DailyConfigWindow { Owner = this }.ShowDialog();
    }

    void ReminderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || ReminderBox.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse((string)item.Tag, out var mins))
        {
            Settings.Current.ReminderMinutes = mins;
            Changed();
        }
    }

    void TestReminderClick(object sender, RoutedEventArgs e) => App.TestReminder();

    void DoneLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || DoneLimitBox.SelectedItem is not ComboBoxItem item) return;
        if (int.TryParse((string)item.Tag, out var limit))
        {
            Settings.Current.DoneLimit = limit;
            Changed();
        }
    }

    void ConfirmDeleteClick(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Settings.Current.ConfirmDelete = ConfirmDeleteBox.IsChecked == true;
        Changed();
    }

    void StartupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (StartupBox.IsChecked == true) run.SetValue("DeskHub", $"\"{Environment.ProcessPath}\"");
            else run.DeleteValue("DeskHub", throwOnMissingValue: false);
            Message.Text = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            StartupBox.IsChecked = StartupBox.IsChecked != true;
            Message.Text = "無法變更開機啟動：" + ex.Message;
        }
    }

    void OpenFolderClick(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(Settings.Dir);
        Process.Start(new ProcessStartInfo("explorer.exe", Settings.Dir) { UseShellExecute = true });
    }

    void CloseClick(object sender, RoutedEventArgs e) => Close();

    void QuitClick(object sender, RoutedEventArgs e) => App.Quit();

    #region Google 日曆設定

    void OnGoogleStateChanged() => Dispatcher.BeginInvoke(RefreshGoogleUi);

    void RefreshGoogleUi()
    {
        var connected = GoogleCalendarService.IsConnected;
        var syncing = GoogleCalendarService.IsSyncing;
        GoogleConnectBtn.Content = connected ? "中斷連結" : "連結帳號";
        GoogleConnectBtn.IsEnabled = !syncing;
        GoogleSyncNowBtn.IsEnabled = connected && !syncing;
        GoogleCalendarBox.IsEnabled = connected && !syncing;

        if (!connected)
        {
            GoogleStatusText.Text = "尚未連結 Google 帳號（需先於 Google Cloud 建立桌面應用程式 OAuth 用戶端）。";
            GoogleCalendarBox.ItemsSource = new[] { new GoogleCalendarInfo("primary", "主日曆 (primary)", true, "", true, true) };
            GoogleCalendarBox.SelectedValue = "primary";
            GoogleVisibleList.Children.Clear();
        }
        else if (syncing)
        {
            GoogleStatusText.Text = "正在與 Google 日曆同步...";
        }
        else if (!string.IsNullOrEmpty(GoogleCalendarService.LastError))
        {
            GoogleStatusText.Text = $"已連結（{GoogleCalendarService.AccountName}）· 錯誤：{GoogleCalendarService.LastError}";
        }
        else
        {
            var last = Settings.Current.GoogleLastSyncAt is DateTime t ? $" · 上次同步 {t:M/d HH:mm}" : "";
            var account = string.IsNullOrEmpty(GoogleCalendarService.AccountName) ? "Google 帳號" : GoogleCalendarService.AccountName;
            GoogleStatusText.Text = $"已連結：{account}{last}";
        }
    }

    async Task LoadGoogleCalendarsAsync()
    {
        var list = await GoogleCalendarService.GetCalendarsAsync();
        if (list.Count == 0) return;

        var writable = list.Where(c => c.CanWrite).ToList();
        if (writable.Count == 0) writable = list;
        GoogleCalendarBox.ItemsSource = writable;
        var currentId = Settings.Current.GoogleCalendarId;
        if (currentId == "primary" && writable.FirstOrDefault(c => c.Primary) is { } pri)
            currentId = pri.Id;
        GoogleCalendarBox.SelectedValue = currentId;
        if (GoogleCalendarBox.SelectedIndex < 0)
            GoogleCalendarBox.SelectedIndex = 0;

        if (Settings.Current.GoogleVisibleCalendarIds.Count == 0)
        {
            foreach (var c in list.Where(c => c.Selected || c.Primary))
                Settings.Current.GoogleVisibleCalendarIds.Add(c.Id);
            Settings.Current.Save();
        }

        GoogleVisibleList.Children.Clear();
        foreach (var cal in list)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            if (!string.IsNullOrEmpty(cal.ColorHex))
            {
                try
                {
                    if (ColorConverter.ConvertFromString(cal.ColorHex) is Color col)
                    {
                        panel.Children.Add(new System.Windows.Shapes.Ellipse
                        {
                            Width = 8,
                            Height = 8,
                            Fill = new SolidColorBrush(col),
                            Margin = new Thickness(0, 0, 6, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                        });
                    }
                }
                catch { }
            }
            panel.Children.Add(new TextBlock { Text = cal.Summary, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });

            var box = new CheckBox
            {
                Content = panel,
                IsChecked = Settings.Current.GoogleVisibleCalendarIds.Contains(cal.Id),
                Margin = new Thickness(0, 4, 0, 0),
            };
            var calId = cal.Id;
            box.Click += async (_, _) =>
            {
                if (box.IsChecked == true) Settings.Current.GoogleVisibleCalendarIds.Add(calId);
                else Settings.Current.GoogleVisibleCalendarIds.Remove(calId);
                Settings.Current.Save();
                if (GoogleCalendarService.IsConnected)
                    await GoogleCalendarService.SyncAllAsync();
            };
            GoogleVisibleList.Children.Add(box);
        }
    }

    void GoogleCredChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        if (sender is TextBox tb && (tb.Text.Contains('\r') || tb.Text.Contains('\n')))
        {
            var cleaned = tb.Text.Replace("\r", "").Replace("\n", "").Trim();
            if (tb.Text != cleaned)
            {
                tb.Text = cleaned;
                tb.CaretIndex = cleaned.Length;
                return;
            }
        }
        Settings.Current.GoogleClientId = GoogleClientIdBox.Text.Trim();
        Settings.Current.GoogleClientSecret = GoogleClientSecretBox.Text.Trim();
        Settings.Current.Save();
    }

    void ImportGoogleJsonClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "選擇 Google OAuth 憑證 JSON 檔案",
            Filter = "JSON 檔案 (*.json)|*.json|所有檔案 (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(dlg.FileName));
            var root = doc.RootElement;
            if (root.TryGetProperty("installed", out var section) || root.TryGetProperty("web", out section))
                root = section;

            var id = root.TryGetProperty("client_id", out var idEl) ? idEl.GetString() ?? "" : "";
            var secret = root.TryGetProperty("client_secret", out var secEl) ? secEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(id))
            {
                Message.Text = "這個 JSON 檔案中找不到 client_id。";
                return;
            }
            GoogleClientIdBox.Text = id.Trim();
            GoogleClientSecretBox.Text = secret.Trim();
            Message.Text = "";
        }
        catch (Exception ex)
        {
            Message.Text = "讀取憑證 JSON 失敗：" + ex.Message;
        }
    }

    async void GoogleConnectClick(object sender, RoutedEventArgs e)
    {
        if (GoogleCalendarService.IsConnected)
        {
            GoogleCalendarService.Disconnect();
            RefreshGoogleUi();
            return;
        }
        GoogleConnectBtn.IsEnabled = false;
        GoogleStatusText.Text = "已開啟瀏覽器，請完成 Google 授權...";
        var (ok, msg) = await GoogleCalendarService.ConnectAsync();
        if (!ok) Message.Text = msg;
        else
        {
            Message.Text = "";
            await LoadGoogleCalendarsAsync();
        }
        RefreshGoogleUi();
    }

    async void GoogleSyncNowClick(object sender, RoutedEventArgs e)
    {
        Message.Text = "";
        var ok = await GoogleCalendarService.SyncAllAsync();
        if (!ok && !string.IsNullOrEmpty(GoogleCalendarService.LastError))
            Message.Text = GoogleCalendarService.LastError;
        RefreshGoogleUi();
    }

    async void GoogleCalendarChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || GoogleCalendarBox.SelectedValue is not string calId) return;
        if (Settings.Current.GoogleCalendarId == calId) return;
        Settings.Current.GoogleCalendarId = calId;
        Settings.Current.Save();
        if (GoogleCalendarService.IsConnected)
            await GoogleCalendarService.SyncAllAsync();
    }

    async void GoogleOptionClick(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        Settings.Current.GoogleSyncTodo = GoogleSyncTodoBox.IsChecked == true;
        Settings.Current.GoogleShowEvents = GoogleShowEventsBox.IsChecked == true;
        Settings.Current.Save();
        Hub.Refresh();
        if (GoogleCalendarService.IsConnected)
            await GoogleCalendarService.SyncAllAsync();
    }

    #endregion
}
