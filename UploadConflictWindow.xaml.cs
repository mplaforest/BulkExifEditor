using System.Windows;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

public partial class UploadConflictWindow : Window
{
    public UploadConflictChoice Result { get; private set; } = UploadConflictChoice.Skip;

    public UploadConflictWindow(string fileName)
    {
        InitializeComponent();
        MessageText.Text = $"\"{fileName}\" already exists in the destination folder. " +
            "What would you like to do?";
    }

    private void Overwrite_Click(object sender, RoutedEventArgs e)
    {
        Result = UploadConflictChoice.Overwrite;
        DialogResult = true;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Result = UploadConflictChoice.Skip;
        DialogResult = true;
    }

    private void OverwriteAll_Click(object sender, RoutedEventArgs e)
    {
        Result = UploadConflictChoice.OverwriteAll;
        DialogResult = true;
    }

    private void SkipAll_Click(object sender, RoutedEventArgs e)
    {
        Result = UploadConflictChoice.SkipAll;
        DialogResult = true;
    }
}
