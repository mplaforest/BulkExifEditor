using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

// File>Book Marks - list every saved login with an editable alias + delete button per
// row, same shape as Mark1Ftp's BookMarksDialog. Separate from File>Servers (ServersWindow),
// which only edits ONE entry's connection details at a time (host/port/username/password),
// same split Mark1Ftp itself uses between ConfigureDialog and BookMarksDialog.
public partial class BookMarksWindow : Window
{
    private readonly ObservableCollection<SavedRemoteCredentials> _logins;

    public BookMarksWindow()
    {
        InitializeComponent();
        _logins = new ObservableCollection<SavedRemoteCredentials>(RemoteCredentialStore.LoadAll());
        BookMarksItemsControl.ItemsSource = _logins;
    }

    private void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is SavedRemoteCredentials login) _logins.Remove(login);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        RemoteCredentialStore.SaveAll(_logins.ToList());
        DialogResult = true;
    }
}
