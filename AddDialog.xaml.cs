using System.Windows;
using System.Windows.Controls;

namespace DeskHub;

// A normal window, not a desktop widget, so it opens above everything.
public partial class AddDialog : Window
{
    internal TodoTask Result => new()
    {
        Title = TitleBox.Text.Trim(),
        DueDate = DueBox.SelectedDate,
        Note = NoteBox.Text.Trim(),
    };

    public AddDialog(DateTime? defaultDue = null)
    {
        InitializeComponent();
        if (defaultDue.HasValue) DueBox.SelectedDate = defaultDue.Value;
        SourceInitialized += (_, _) => NativeBackdrop.ApplyTitleBarTheme(this);
        Loaded += (_, _) => { Activate(); TitleBox.Focus(); };
    }

    void TitleChanged(object sender, TextChangedEventArgs e) => AddButton.IsEnabled = TitleBox.Text.Trim() != "";

    void AddClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
