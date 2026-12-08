using System.Windows;

namespace ExifBatchEditor;

public partial class RemoteRenameWindow : Window
{
    public string ResultNewName { get; private set; } = string.Empty;

    // title/prompt let this same dialog double as a "New Folder" prompt (MainWindow's
    // RemoteCreateFolder_Click) without a second near-identical window.
    public RemoteRenameWindow(string currentName, string title = "Rename", string prompt = "New name:")
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        NewNameBox.Text = currentName;
        NewNameBox.Focus();
        NewNameBox.SelectAll();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string name = NewNameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Enter a name.", "Rename", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultNewName = name;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
