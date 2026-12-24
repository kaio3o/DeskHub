using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DeskHub;

// Every control applies and saves at once.
public partial class SettingsWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static SettingsWindow? open;
    readonly bool ready;
    readonly DispatcherTimer credSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public static void Open()
    {
        open ??= new SettingsWindow();
        open.Show();
        open.Activate();
    }

    SettingsWindow()
    {
        InitializeComponent();
        ThemeManager.Reload(); // 手動放進 themes 資料夾的主題，打開設定就看得到
        var s = Settings.Current;
        BuildThemeCards();
        BuildAccentSwatches();
        AccentHexBox.Text = s.AccentOverride ?? "";
        UpdateResetAccentButton();
        NotifyBox.IsChecked = s.Notify;
        ConfirmDeleteBox.IsChecked = s.ConfirmDelete;
        WorkspaceHideOnCloseBox.IsChecked = s.WorkspaceHideOnClose;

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

        credSaveTimer.Tick += (_, _) => { credSaveTimer.Stop(); Settings.Current.Save(); };
        VersionText.Text = $"目前版本 {Updater.Current.ToString(3)}";
        UpdateBtn.IsEnabled = !Updating;
        Closed += (_, _) =>
        {
            if (credSaveTimer.IsEnabled) { credSaveTimer.Stop(); Settings.Current.Save(); }
            GoogleCalendarService.StateChanged -= OnGoogleStateChanged;
            open = null;
        };
        ready = true;
    }

    public static void RefreshThemes() => open?.BuildThemeCards();

    static App App => (App)Application.Current;

    void BuildThemeCards()
    {
        ThemeGrid.Children.Clear();
        var activeId = ThemeManager.Current.Id;
        CurrentThemeLabel.Text = ThemeManager.Current.Name;

        foreach (var theme in ThemeManager.All)
        {
            var selected = theme.Id == activeId;
            var stack = new StackPanel();

            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var swatches = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            foreach (var hex in theme.Swatches)
            {
                var col = (Color)ColorConverter.ConvertFromString(hex);
                swatches.Children.Add(new Ellipse
                {
                    Width = 9,
                    Height = 9,
                    Fill = new SolidColorBrush(col),
                    Stroke = new SolidColorBrush(Color.FromArgb(0x45, 0x80, 0x80, 0x80)),
                    StrokeThickness = 1,
                    Margin = new Thickness(0, 0, 3, 0),
                });
            }
            DockPanel.SetDock(swatches, Dock.Left);
            top.Children.Add(swatches);

            var cat = new TextBlock
            {
                Text = theme.Category,
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            cat.SetResourceReference(TextBlock.ForegroundProperty, selected ? "Accent" : "Faint");
            top.Children.Add(cat);
            stack.Children.Add(top);

            var title = new TextBlock
            {
                Text = theme.Name,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            stack.Children.Add(title);

            var sub = new TextBlock
            {
                Text = theme.Subtitle,
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            stack.Children.Add(sub);

            var card = new Border
            {
                Child = stack,
                Margin = new Thickness(3),
                Padding = new Thickness(9, 7, 9, 7),
                BorderThickness = new Thickness(selected ? 1.5 : 1),
                Cursor = Cursors.Hand,
                ToolTip = $"{theme.Name} — {theme.Subtitle}",
            };
            card.SetResourceReference(Border.CornerRadiusProperty, "ControlCornerRadius");
            card.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSoft" : "InputBg");
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "OutlineVariant");

            var id = theme.Id;
            card.MouseEnter += (_, _) =>
            {
                if (id != ThemeManager.Current.Id) card.SetResourceReference(Border.BackgroundProperty, "CardHover");
            };
            card.MouseLeave += (_, _) =>
            {
                if (id != ThemeManager.Current.Id) card.SetResourceReference(Border.BackgroundProperty, "InputBg");
            };
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (id == ThemeManager.Current.Id) return;
                App.ApplyTheme(id);
            };

            ThemeGrid.Children.Add(card);
        }
    }

    static readonly string[] AccentPresets =
    [
        "#E6AF58", "#C6AFFA", "#FF8FA3", "#38BDF8",
        "#2DD4BF", "#84CC16", "#FB923C", "#FB7185",
    ];

    bool suppressAccentHex;

    void BuildAccentSwatches()
    {
        AccentSwatches.Children.Clear();
        var current = Settings.Current.AccentOverride;
        foreach (var hex in AccentPresets)
        {
            var isSelected = string.Equals(current, hex, StringComparison.OrdinalIgnoreCase);
            var col = (Color)ColorConverter.ConvertFromString(hex);
            var dot = new Ellipse
            {
                Width = isSelected ? 18 : 16,
                Height = isSelected ? 18 : 16,
                Fill = new SolidColorBrush(col),
                StrokeThickness = isSelected ? 2 : 1,
                Margin = new Thickness(0, 0, 5, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"套用強調色 {hex}",
            };
            dot.SetResourceReference(Shape.StrokeProperty, isSelected ? "Text" : "OutlineVariant");
            var picked = hex;
            dot.MouseLeftButtonUp += (_, _) => ApplyAccentOverride(picked);
            AccentSwatches.Children.Add(dot);
        }
    }

    void ApplyAccentOverride(string? hex)
    {
        Settings.Current.AccentOverride = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim().ToUpperInvariant();
        Settings.Current.Save();

        suppressAccentHex = true;
        AccentHexBox.Text = Settings.Current.AccentOverride ?? "";
        suppressAccentHex = false;

        App.ApplyTheme(ThemeManager.Current.Id);
        BuildAccentSwatches();
        UpdateResetAccentButton();
    }

    void AccentHexChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || suppressAccentHex) return;
        var text = AccentHexBox.Text.Trim();
        if (string.IsNullOrEmpty(text))
        {
            Settings.Current.AccentOverride = null;
            Settings.Current.Save();
            App.ApplyTheme(ThemeManager.Current.Id);
            BuildAccentSwatches();
            UpdateResetAccentButton();
            return;
        }
        if (text.Length == 7 && text.StartsWith('#') && ThemeManager.TryParseColor(text, out _))
        {
            Settings.Current.AccentOverride = text.ToUpperInvariant();
            Settings.Current.Save();
            App.ApplyTheme(ThemeManager.Current.Id);
            BuildAccentSwatches();
            UpdateResetAccentButton();
        }
    }

    void ResetAccentClick(object sender, RoutedEventArgs e) => ApplyAccentOverride(null);

    void UpdateResetAccentButton()
    {
        ResetAccentBtn.IsEnabled = !string.IsNullOrWhiteSpace(Settings.Current.AccentOverride);
    }

    void OptionClick(object sender, RoutedEventArgs e)
    {
        Settings.Current.Notify = NotifyBox.IsChecked == true;
        Settings.Current.ConfirmDelete = ConfirmDeleteBox.IsChecked == true;
        Settings.Current.WorkspaceHideOnClose = WorkspaceHideOnCloseBox.IsChecked == true;
        Settings.Current.Save();
    }

    void TestNotifyClick(object sender, RoutedEventArgs e) => Reminders.Test();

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

    // 下載途中關掉設定視窗，更新仍會繼續
    internal static bool Updating { get; private set; }

    async void UpdateClick(object sender, RoutedEventArgs e)
    {
        Updating = true;
        UpdateBtn.IsEnabled = false;
        Message.Text = "";
        VersionText.Text = "正在檢查更新…";
        var status = $"目前版本 {Updater.Current.ToString(3)}";
        try
        {
            if (await Updater.CheckAsync() is not { } update)
            {
                status += "，已是最新版本";
                return;
            }
            if (!Dialogs.Show(this, $"有新版本 {update.Version}", Dialogs.Text("下載完成後，DeskHub 會自動重新啟動。任務、隨手記和設定都會保留。"), "更新")) return;
            await Updater.DownloadAndLaunchAsync(update, new Progress<int>(p => VersionText.Text = $"正在下載 {update.Version}… {p}%"));
            App.Quit();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException
            or InvalidDataException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            Message.Text = "更新失敗：" + ex.Message;
        }
        finally
        {
            Updating = false;
            UpdateBtn.IsEnabled = true;
            VersionText.Text = status;
        }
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
                Hub.Refresh(ChangeSource.GoogleEvents);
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
        credSaveTimer.Stop();
        credSaveTimer.Start();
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
            if (!Dialogs.Confirm(this, "中斷 Google 連結", "這台電腦上的登入憑證和行程快取會刪除，要再使用得重新授權。Google 日曆上的資料不受影響。", "中斷連結")) return;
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
