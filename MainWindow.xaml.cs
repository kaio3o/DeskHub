using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Identity.Client;

namespace DeskHub;

public partial class MainWindow : Window
{
    readonly Settings settings = Settings.Load();
    readonly SemaphoreSlim gate = new(1); // one Graph operation at a time, in click order
    TodoClient? client;
    bool fillingLists;

    public MainWindow()
    {
        InitializeComponent();
        Width = settings.Width;
        Height = settings.Height;
        // Ignore a saved position that is no longer on any screen.
        if (settings.Left is double x && settings.Top is double y
            && x > SystemParameters.VirtualScreenLeft - Width + 80
            && x < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
            && y >= SystemParameters.VirtualScreenTop
            && y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
            (Left, Top) = (x, y);
        ClientIdBox.Text = settings.ClientId;

        SourceInitialized += (_, _) => DesktopLayer.Attach(this);
        Closing += (_, _) => SavePlacement();
        Loaded += async (_, _) => { if (settings.ClientId != "") await Run(Reload); };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        timer.Tick += async (_, _) => { if (client != null && gate.CurrentCount > 0) await Run(Reload); };
        timer.Start();
    }

    // Every network action goes through here; on failure the board keeps what it had.
    async Task Run(Func<Task> action)
    {
        await gate.WaitAsync();
        try
        {
            await action();
        }
        catch (MsalUiRequiredException)
        {
            SignInPanel.Visibility = Visibility.Visible;
            StatusText.Text = "請登入 Microsoft。";
        }
        catch (Exception e)
        {
            StatusText.Text = "失敗：" + e.Message;
        }
        finally
        {
            gate.Release();
        }
    }

    async Task Reload()
    {
        client ??= await TodoClient.Create(settings.ClientId);
        var lists = await client.Lists();
        var selected = lists.FirstOrDefault(l => l.Id == settings.ListId)
            ?? lists.FirstOrDefault(l => l.IsDefault) ?? lists.FirstOrDefault();
        fillingLists = true;
        ListBox_.ItemsSource = lists;
        ListBox_.SelectedItem = selected;
        fillingLists = false;
        settings.ListId = selected?.Id ?? "";
        var tasks = selected == null ? [] : await client.Load(selected.Id);

        Column0.ItemsSource = tasks.Where(t => t.Column == 0).ToList();
        Column1.ItemsSource = tasks.Where(t => t.Column == 1).ToList();
        Column2.ItemsSource = tasks.Where(t => t.Column == 2).OrderByDescending(t => t.CompletedAt).Take(20).ToList();
        SignInPanel.Visibility = Visibility.Collapsed;
        Board.Visibility = Visibility.Visible;
        StatusText.Text = $"已同步 {DateTime.Now:HH:mm}";
    }

    // Change, then reload so the board always shows what the server has.
    Task Change(Func<TodoClient, string, Task> change)
    {
        var listId = settings.ListId; // captured now: the user may switch lists while this waits
        return Run(async () =>
        {
            if (client == null || listId == "") return;
            await change(client, listId);
            await Reload();
        });
    }

    async void SignInClick(object sender, RoutedEventArgs e)
    {
        var id = ClientIdBox.Text.Trim();
        if (!Guid.TryParse(id, out _)) { StatusText.Text = "識別碼格式不對，應該像 xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx。"; return; }
        if (id != settings.ClientId) { settings.ClientId = id; client = null; settings.Save(); }
        StatusText.Text = "請在瀏覽器完成登入…";
        await Run(async () =>
        {
            client ??= await TodoClient.Create(id);
            await client.SignIn();
            await Reload();
        });
    }

    async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (settings.ClientId != "") await Run(Reload);
    }

    async void ListChanged(object sender, SelectionChangedEventArgs e)
    {
        if (fillingLists || ListBox_.SelectedItem is not TodoList list) return;
        settings.ListId = list.Id;
        settings.Save();
        await Run(Reload);
    }

    async void MoveClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var task = (TodoTask)button.DataContext;
        var status = TodoTask.StatusOf(task.Column + int.Parse((string)button.Tag));
        await Change((c, list) => c.SetStatus(list, task.Id, status));
    }

    async void StepClick(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        var step = (Step)box.DataContext;
        var isChecked = box.IsChecked == true;
        await Change((c, list) => c.SetStep(list, step, isChecked));
    }

    async void AddClick(object sender, RoutedEventArgs e) => await AddTask();

    async void NewTitleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await AddTask();
    }

    async Task AddTask()
    {
        var title = NewTitle.Text.Trim();
        if (title == "") return;
        NewTitle.Clear();
        await Change(async (c, list) =>
        {
            try { await c.Add(list, title); }
            catch { NewTitle.Text = title; throw; } // keep what was typed
        });
    }

    void HeaderDrag(object sender, MouseButtonEventArgs e)
    {
        DragMove();
        SavePlacement();
    }

    void SavePlacement()
    {
        (settings.Left, settings.Top, settings.Width, settings.Height) = (Left, Top, ActualWidth, ActualHeight);
        settings.Save();
    }

    void CloseClick(object sender, RoutedEventArgs e) => Close();
}
