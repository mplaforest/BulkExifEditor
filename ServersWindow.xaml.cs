using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using ExifBatchEditor.Remote;

namespace ExifBatchEditor;

// File>Servers - mirrors Mark1Ftp's ConfigureDialog: a dropdown picks "New..." or an
// existing saved login, editing/creating ONE entry's connection details at a time. No
// delete here - that lives in File>Book Marks (BookMarksWindow), same split Mark1Ftp
// itself uses between ConfigureDialog and BookMarksDialog. Unlike ConfigureDialog, there's
// no SSH key / Default Path section - ExifBatchEditor's SftpRemoteClient only supports
// password auth and has no per-login default-path concept, so those fields would have
// nothing real behind them.
public partial class ServersWindow : Window
{
    private List<SavedRemoteCredentials> _savedLogins = new();

    public ServersWindow()
    {
        InitializeComponent();
        PopulateHostSelector();
    }

    private void PopulateHostSelector()
    {
        _savedLogins = RemoteCredentialStore.LoadAll();
        HostSelector.Items.Clear();
        HostSelector.Items.Add("New...");
        foreach (var login in _savedLogins) HostSelector.Items.Add(login.Label);
        HostSelector.SelectedIndex = 0;
    }

    private void HostSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = HostSelector.SelectedIndex;
        if (index <= 0) ClearFields();
        else LoadLogin(_savedLogins[index - 1]);
    }

    private void ClearFields()
    {
        HostBox.Text = "";
        PortBox.Text = "21";
        UsernameBox.Text = "";
        SetPassword("");
    }

    private void LoadLogin(SavedRemoteCredentials login)
    {
        HostBox.Text = login.Host;
        PortBox.Text = login.Port.ToString();
        UsernameBox.Text = login.Username;
        SetPassword(RemoteCredentialStore.TryDecryptPassword(login) ?? "");
    }

    // Same eye-toggle mirror pattern as the main login bar - PasswordBox can't bind its
    // Password property, so the visible TextBox mirror only gets copied at these moments.
    private string CurrentPassword =>
        ShowPasswordToggle.IsChecked == true ? PasswordVisibleBox.Text : PasswordBox.Password;

    private void SetPassword(string password)
    {
        PasswordBox.Password = password;
        PasswordVisibleBox.Text = password;
    }

    private void ShowPasswordToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (ShowPasswordToggle.IsChecked == true)
        {
            PasswordVisibleBox.Text = PasswordBox.Password;
            PasswordBox.Visibility = Visibility.Collapsed;
            PasswordVisibleBox.Visibility = Visibility.Visible;
        }
        else
        {
            PasswordBox.Password = PasswordVisibleBox.Text;
            PasswordVisibleBox.Visibility = Visibility.Collapsed;
            PasswordBox.Visibility = Visibility.Visible;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string host = HostBox.Text.Trim();
        string username = UsernameBox.Text.Trim();
        string password = CurrentPassword;
        if (host.Length == 0) { ShowError("Enter a hostname."); return; }
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            ShowError("Port must be a number between 1 and 65535.");
            return;
        }

        var protocol = port == 22 ? RemoteProtocol.Sftp : RemoteProtocol.Ftp;
        RemoteCredentialStore.SaveOrUpdate(protocol, host, port, username, password);
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
