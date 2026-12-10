using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

// File>Servers and File>Book Marks both open this same window - "Book Marks" is just the
// alias field on the same list of saved logins Servers already manages, not a separate
// data model.
public partial class ServersWindow : Window
{
    private readonly ObservableCollection<SavedRemoteCredentials> _logins;

    public ServersWindow()
    {
        InitializeComponent();
        _logins = new ObservableCollection<SavedRemoteCredentials>(RemoteCredentialStore.LoadAll());
        ServersItemsControl.ItemsSource = _logins;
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
