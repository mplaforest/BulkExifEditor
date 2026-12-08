using System.Windows;

namespace ExifBatchEditor;

public partial class RemoteRenameWindow : Window
{
    public string ResultNewName { get; private set; } = string.Empty;

    public RemoteRenameWindow(string currentName)
    {
        InitializeComponent();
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
