using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeskHub;

public partial class TodoView : UserControl
{
    public const string DragFormat = "DeskHub.Task";
    Point? pressed;
    bool isKanban = true;
    string listFilter = "all"; // all, doing, done

    public TodoView()
    {
        InitializeComponent();
        Hub.Changed += Render;
        Render();
    }

    void OnViewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateResponsiveLayout();

    void UpdateResponsiveLayout()
    {
        var w = ActualWidth;
        if (w <= 0) return;

        bool narrowHeader = w < 360;
        SubtitleText.Visibility = narrowHeader ? Visibility.Collapsed : Visibility.Visible;
        RatioBorder.Visibility = w < 310 ? Visibility.Collapsed : Visibility.Visible;

        if (!isKanban) return;

        bool stacked = w < 430;
        KanbanBoard.Columns = stacked ? 1 : 3;
        KanbanBoard.Rows = stacked ? 3 : 1;

        var colMargin = stacked ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 8, 0);
        ColBorder0.Margin = colMargin;
        ColBorder1.Margin = colMargin;
        ColBorder2.Margin = new Thickness(0);

        if (stacked)
        {
            KanbanBoard.Height = double.NaN;
            KanbanScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        else
        {
            KanbanBoard.Height = KanbanScroll.ActualHeight > 0 ? KanbanScroll.ActualHeight : double.NaN;
            KanbanScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }
    }

    void Render()
    {
        var activeCount = Hub.Tasks.Count(t => t.Column != 2);
        var doneCount = Hub.Tasks.Count(t => t.Column == 2);
        var totalCount = Hub.Tasks.Count;
        SubtitleText.Text = $"{DateTime.Today:M月d日} · 尚有 {activeCount} 項待完成";
        RatioBadge.Text = $"{doneCount}/{totalCount}";

        // 模式按鈕與容器切換
        KanbanScroll.Visibility = isKanban ? Visibility.Visible : Visibility.Collapsed;
        ListBoard.Visibility = isKanban ? Visibility.Collapsed : Visibility.Visible;
        StyleModeButton(ListModeBtn, !isKanban);
        StyleModeButton(KanbanModeBtn, isKanban);
        UpdateResponsiveLayout();

        var query = (SearchBox?.Text ?? "").Trim();
        bool MatchQuery(TodoTask t) =>
            query == "" || t.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || t.Note.Contains(query, StringComparison.OrdinalIgnoreCase);

        // Fresh lists each time, so WPF rebuilds the cards with current values.
        var list0 = Hub.Tasks.Where(t => t.Column == 0 && MatchQuery(t)).ToList();
        var list1 = Hub.Tasks.Where(t => t.Column == 1 && MatchQuery(t)).ToList();
        // Older completed tasks stay in the file, they are only hidden beyond DoneLimit.
        var doneQuery = Hub.Tasks.Where(t => t.Column == 2 && MatchQuery(t)).OrderByDescending(t => t.CompletedAt);
        var list2 = (Settings.Current.DoneLimit > 0 ? doneQuery.Take(Settings.Current.DoneLimit) : doneQuery).ToList();

        Column0.ItemsSource = list0;
        Column1.ItemsSource = list1;
        Column2.ItemsSource = list2;

        Count0.Text = list0.Count.ToString();
        Count1.Text = list1.Count.ToString();
        Count2.Text = list2.Count.ToString();

        Empty0.Visibility = list0.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty1.Visibility = list1.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty2.Visibility = list2.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // 清單模式篩選
        var filtered = Hub.Tasks.Where(t =>
            (listFilter == "all" || (listFilter == "doing" && t.Column != 2) || (listFilter == "done" && t.Column == 2))
            && MatchQuery(t))
            .OrderBy(t => t.IsDone)
            .ThenBy(t => t.DueDate ?? DateTime.MaxValue)
            .ToList();
        ListItems.ItemsSource = filtered;
        ListEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        StyleFilterButton(FilterAllBtn, listFilter == "all");
        StyleFilterButton(FilterDoingBtn, listFilter == "doing");
        StyleFilterButton(FilterDoneBtn, listFilter == "done");

        StatusText.Text = Hub.Status;

        // Items does not carry per-item state, so mark the selected card once containers exist.
        Dispatcher.BeginInvoke(() =>
        {
            var targets = isKanban ? new[] { Column0, Column1, Column2 } : new[] { ListItems };
            foreach (var column in targets)
                foreach (var item in column.Items)
                    if (column.ItemContainerGenerator.ContainerFromItem(item) is ContentPresenter presenter)
                    {
                        presenter.ApplyTemplate();
                        if (presenter.ContentTemplate.FindName("Frame", presenter) is Border frame)
                        {
                            frame.SetResourceReference(Border.BorderBrushProperty, item == Hub.Selected ? "Accent" : "CardBorder");
                            if (item == Hub.Selected) frame.BorderThickness = new Thickness(2);
                            else frame.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
                        }
                    }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    static void StyleModeButton(Button btn, bool active)
    {
        if (active)
            btn.SetResourceReference(Button.BackgroundProperty, "SurfaceLowest");
        else
            btn.Background = System.Windows.Media.Brushes.Transparent;
        btn.SetResourceReference(Button.ForegroundProperty, active ? "Accent" : "Subtle");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    static void StyleFilterButton(Button btn, bool active)
    {
        btn.SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "InputBg");
        btn.SetResourceReference(Button.ForegroundProperty, active ? "AccentText" : "Subtle");
        btn.SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "OutlineVariant");
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    void ListModeClick(object sender, RoutedEventArgs e) { isKanban = false; Render(); }
    void KanbanModeClick(object sender, RoutedEventArgs e) { isKanban = true; Render(); }

    void FilterClick(object sender, RoutedEventArgs e)
    {
        listFilter = (string)((FrameworkElement)sender).Tag;
        Render();
    }

    void SearchChanged(object sender, TextChangedEventArgs e) => Render();

    void SearchToggleClick(object sender, RoutedEventArgs e)
    {
        bool show = SearchBar.Visibility != Visibility.Visible;
        SearchBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) SearchBox.Focus();
        else if (SearchBox.Text != "") SearchBox.Clear();
    }

    void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBar.Visibility = Visibility.Collapsed;
    }

    void SearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        SearchBox.Clear();
        SearchBar.Visibility = Visibility.Collapsed;
    }

    static TodoTask? ContextTask(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement fe
            ? fe.DataContext as TodoTask
            : null;

    void ContextMoveClick(object sender, RoutedEventArgs e)
    {
        if (ContextTask(sender) is not TodoTask task) return;
        task.SetColumn(int.Parse((string)((MenuItem)sender).Tag));
        Hub.Commit();
    }

    void ContextDueClick(object sender, RoutedEventArgs e)
    {
        if (ContextTask(sender) is not TodoTask task) return;
        task.DueDate = (string)((MenuItem)sender).Tag switch
        {
            "today" => DateTime.Today,
            "tomorrow" => DateTime.Today.AddDays(1),
            _ => null,
        };
        Hub.Commit();
    }

    void ContextDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ContextTask(sender) is not TodoTask task) return;
        if (Settings.Current.ConfirmDelete &&
            MessageBox.Show(Window.GetWindow(this), $"刪除「{task.Title}」？無法復原。", "DeskHub",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Hub.QueueGoogleDelete(task);
        Hub.Tasks.Remove(task);
        if (Hub.Selected == task) Hub.Select(null);
        Hub.Commit();
    }

    static TodoTask TaskOf(object sender) => (TodoTask)((FrameworkElement)sender).DataContext;

    // The checkbox handles its own mouse-down, so these never fire for it.
    void CardDown(object sender, MouseButtonEventArgs e) => pressed = e.GetPosition(this);

    void CardMove(object sender, MouseEventArgs e)
    {
        if (pressed is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(this) - start;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        pressed = null;
        Hub.Dragged = TaskOf(sender);
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(DragFormat, ""), DragDropEffects.Move);
        Hub.Dragged = null;
    }

    void CardUp(object sender, MouseButtonEventArgs e)
    {
        if (pressed == null) return;
        pressed = null;
        var target = TaskOf(sender);
        Hub.Select(Hub.Selected == target ? null : target);
    }

    void CardKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && e.OriginalSource == sender) Hub.Select(TaskOf(sender));
    }

    void ColumnDragEnter(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DragFormat)) return;
        ((Border)sender).SetResourceReference(Border.BorderBrushProperty, "Accent");
    }

    void ColumnDragLeave(object sender, DragEventArgs e) =>
        ((Border)sender).SetResourceReference(Border.BorderBrushProperty, "ColumnBorder");

    void ColumnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void ColumnDrop(object sender, DragEventArgs e)
    {
        ((Border)sender).SetResourceReference(Border.BorderBrushProperty, "ColumnBorder");
        if (!e.Data.GetDataPresent(DragFormat) || Hub.Dragged is not TodoTask task) return;
        task.SetColumn(int.Parse((string)((FrameworkElement)sender).Tag));
        Hub.Commit();
    }

    void DoneClick(object sender, RoutedEventArgs e)
    {
        TaskOf(sender).SetColumn(((CheckBox)sender).IsChecked == true ? 2 : 0);
        Hub.Commit();
    }

    void QuickAddKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            QuickAddBox.Clear();
            return;
        }
        if (e.Key != Key.Enter) return;
        var title = QuickAddBox.Text.Trim();
        if (title == "") return;
        var task = new TodoTask { Title = title };
        QuickAddBox.Clear();
        Hub.Tasks.Add(task);
        Hub.Commit();
        QuickAddBox.Focus();
    }

    void AddClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AddDialog();
        if (dialog.ShowDialog() != true) return;
        Hub.Tasks.Add(dialog.Result);
        Hub.Commit();
    }
}
