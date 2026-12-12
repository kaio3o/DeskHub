using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DeskHub;

public partial class DetailView : UserControl
{
    readonly DispatcherTimer autosave;
    TodoTask? task;
    bool filling, dirty;

    public DetailView()
    {
        InitializeComponent();
        autosave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        autosave.Tick += (_, _) => FlushText();
        Hub.Changed += Render;
        Render();
    }

    void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = ActualWidth >= 400;
        MetaGrid.Columns = wide ? 2 : 1;
        StatusRow.Margin = wide ? new Thickness(6, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }

    void Render()
    {
        if (task != Hub.Selected)
        {
            autosave.Stop();
            dirty = false;
            NewStep.Clear();
        }
        task = Hub.Selected;
        Empty.Visibility = task == null ? Visibility.Visible : Visibility.Collapsed;
        Form.Visibility = task == null ? Visibility.Collapsed : Visibility.Visible;
        if (task == null) return;
        filling = true;
        if (!TitleBox.IsKeyboardFocused && TitleBox.Text.Trim() != task.Title) TitleBox.Text = task.Title;
        if (!NoteBox.IsKeyboardFocused && NoteBox.Text != task.Note) NoteBox.Text = task.Note;
        StatusBox.SelectedIndex = task.Column;
        StatusPillText.Text = task.Column switch { 1 => "進行中", 2 => "已完成", _ => "待處理" };
        GoogleSyncPill.Visibility = task.IsGoogleSynced ? Visibility.Visible : Visibility.Collapsed;
        if (task.GoogleSyncedAt is DateTime syncedAt)
            GoogleSyncPill.ToolTip = $"已同步至 Google 日曆（{syncedAt:M/d HH:mm}）";
        DueBox.SelectedDate = task.DueDate;
        ClearDueBtn.Visibility = task.DueDate.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Steps.ItemsSource = task.Steps.ToList();
        var doneCount = task.Steps.Count(s => s.Done);
        var totalCount = task.Steps.Count;
        StepCount.Text = totalCount > 0 ? $"{doneCount} / {totalCount} 已完成" : "尚無細項";
        StepBar.Maximum = Math.Max(1, totalCount);
        StepBar.Value = totalCount > 0 ? doneCount : 0;
        filling = false;
    }

    void FlushText()
    {
        autosave.Stop();
        if (!dirty) return;
        dirty = false;
        Hub.Commit();
    }

    void TitleChanged(object sender, TextChangedEventArgs e)
    {
        if (filling || task == null || TitleBox.Text.Trim() == "") return;
        task.Title = TitleBox.Text.Trim();
        dirty = true;
        autosave.Stop();
        autosave.Start();
    }

    void NoteChanged(object sender, TextChangedEventArgs e)
    {
        if (filling || task == null) return;
        task.Note = NoteBox.Text;
        dirty = true;
        autosave.Stop();
        autosave.Start();
    }

    void TextDone(object sender, KeyboardFocusChangedEventArgs e) => FlushText();

    void StatusChanged(object sender, SelectionChangedEventArgs e)
    {
        if (filling || task == null) return;
        task.SetColumn(StatusBox.SelectedIndex);
        Hub.Commit();
    }

    void DueChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (filling || task == null) return;
        task.DueDate = DueBox.SelectedDate;
        ClearDueBtn.Visibility = task.DueDate.HasValue ? Visibility.Visible : Visibility.Collapsed;
        Hub.Commit();
    }

    void ClearDueClick(object sender, RoutedEventArgs e)
    {
        if (task == null) return;
        DueBox.SelectedDate = null;
    }

    void AddCurrentStep()
    {
        var name = NewStep.Text.Trim();
        if (name == "" || task == null) return;
        task.Steps.Add(new Step { Name = name });
        NewStep.Clear();
        Hub.Commit();
    }

    void NewStepKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddCurrentStep();
    }

    void AddStepClick(object sender, RoutedEventArgs e) => AddCurrentStep();

    void StepClick(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        ((Step)box.DataContext).Done = box.IsChecked == true;
        Hub.Commit();
    }

    void RemoveStep(object sender, RoutedEventArgs e)
    {
        task?.Steps.Remove((Step)((Button)sender).DataContext);
        Hub.Commit();
    }

    void DeleteClick(object sender, RoutedEventArgs e)
    {
        if (task is not TodoTask doomed) return;
        if (Settings.Current.ConfirmDelete &&
            MessageBox.Show(Window.GetWindow(this), $"刪除「{doomed.Title}」？無法復原。", "DeskHub",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Hub.QueueGoogleDelete(doomed);
        Hub.Tasks.Remove(doomed);
        Hub.Select(null);
        Hub.Commit();
    }
}
