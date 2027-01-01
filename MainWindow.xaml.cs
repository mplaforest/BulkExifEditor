using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ExifBatchEditor.Imaging;
using ExifBatchEditor.Models;
using ExifBatchEditor.Remote;
using ExifLibrary;
using Microsoft.Web.WebView2.Core;
// Aliased (rather than a blanket "using Microsoft.VisualBasic.FileIO") because that
// namespace's own SearchOption collides with System.IO.SearchOption used elsewhere here.
using VbFileIO = Microsoft.VisualBasic.FileIO;

namespace ExifBatchEditor;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<FileEntry> Files = new();
    private readonly ObservableCollection<TagRow> CurrentTags = new();
    private FileEntry? _currentEntry;

    public MainWindow()
    {
        InitializeComponent();

        FileListBox.ItemsSource = Files;
        // Sorts the VIEW only (via CollectionViewSource, not the underlying Files
        // collection's own order) - Name and Modified are clickable, same as Explorer's
        // column headers (see FileListColumnHeader_Click). GridViewColumnHeader.Click
        // bubbles up through the ListView, so one handler here covers every column header
        // rather than needing one per column in XAML.
        FileListBox.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(FileListColumnHeader_Click));
        TagGrid.ItemsSource = CurrentTags;
        DuplicateGroupsItemsControl.ItemsSource = DuplicateGroups;
        InitUploadQueue();
        PopulateSavedLoginsComboBox();
        InitializeTransferMenuCheckedState();
        Files.CollectionChanged += (_, _) => RecomputeLocalPathBreadcrumb();

        _editRecomputeTimer.Tick += (_, _) =>
        {
            _editRecomputeTimer.Stop();
            RenderEditedPreview();
        };

        _ = InitMapAsync();
    }

    // Switches which entry the Edit panel/live preview pipeline is wired to - keeps the
    // PhotoEditState.PropertyChanged subscription (drives the live preview) in sync with
    // whichever entry is actually selected, and resets the crop overlay toggle since
    // crop coordinates are specific to one image's dimensions.
    private void SetCurrentEntry(FileEntry? entry)
    {
        if (_currentEntry != null)
            _currentEntry.Edit.PropertyChanged -= EditState_PropertyChanged;

        _currentEntry = entry;
        EditPanelRoot.DataContext = entry;

        if (_currentEntry != null)
            _currentEntry.Edit.PropertyChanged += EditState_PropertyChanged;
    }

    private readonly DispatcherTimer _editRecomputeTimer = new() { Interval = TimeSpan.FromMilliseconds(20) };

    private void EditState_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        _editRecomputeTimer.Stop();
        _editRecomputeTimer.Start();
    }

    // --- FTP/SFTP ---
    // RemoteBrowserPanelRoot and the Exif Tags editor live in separate tabs of
    // RightPanelTabControl (see FtpConnect_Click/RemoteDisconnect_Click, which just flip
    // SelectedItem) rather than one replacing the other via Visibility - the user can
    // freely switch tabs while connected instead of the FTP panel forcing tag editing out
    // of view. The login bar is hidden until the toolbar's FTP/SFTP button is clicked,
    // stays visible through a successful connect, and hides again on disconnect (so
    // reconnecting needs the toolbar button again, same as the very first connect).
    // ConnectionStatusLight is the at-a-glance connected indicator; the Connect button
    // itself also doubles as Disconnect once connected.

    // Edit/Map (EditMapPanelRoot) and the right-side tab panel (RightTabPanelRoot) share
    // column 2 of MainContentPanelRoot's Grid, split across two rows (a splitter row sits
    // between them) - Preview, in column 0, is a completely separate column and is never
    // touched by this. While the FTP tab is selected, Edit/Map (irrelevant there - nothing
    // is being EXIF-edited while just browsing/uploading) is hidden and the tab panel
    // instead grows a RowSpan to cover that now-freed space too, giving the FTP tab (and
    // Upload Progress within it) substantially more height. Reverts the moment Exif Tags
    // is selected again, by the user or programmatically (FtpConnect_Click/
    // RemoteDisconnect_Click, which both just flip RightPanelTabControl.SelectedItem).
    private void RightPanelTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        bool ftpActive = RightPanelTabControl.SelectedItem == FtpTabItem;
        Grid.SetRowSpan(RightTabPanelRoot, ftpActive ? 3 : 1);
        EditMapPanelRoot.Visibility = ftpActive ? Visibility.Collapsed : Visibility.Visible;
        MainHorizontalSplitter.SetValue(Grid.ColumnSpanProperty, ftpActive ? 1 : 3);
    }

    private IRemoteFileClient? _remoteClient;
    private RemoteProtocol _remoteProtocol;
    private string _remotePath = "/";
    private readonly ObservableCollection<RemoteEntryItem> RemoteEntries = new();

    // Guards every use of the PRIMARY remote connection (_remoteClient) against overlapping
    // commands - FluentFTP/SSH.NET's client classes are not safe to use concurrently from a
    // single instance. Uploads already avoid this entirely (each worker clones its own
    // dedicated connection - see UploadQueueManager); this is specifically for the primary
    // connection's own listing/rename/delete/create-folder operations, all driven from the
    // UI thread but each with their own await point, during which the UI thread is free to
    // process OTHER input - e.g. pressing F5 to refresh while a Delete initiated moments
    // earlier is still in flight. Two FTP/SFTP commands actually overlapping on the wire
    // this way is the most likely explanation for a raw, otherwise-unexplained
    // NullReferenceException surfacing from deep inside the library on an occasional F5.
    private readonly SemaphoreSlim _remoteClientGate = new(1, 1);

    // --- Menu bar: Files > Servers / Book Marks, Transfer > * ---

    private void ServersMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var window = new ServersWindow { Owner = this };
        if (window.ShowDialog() == true) PopulateSavedLoginsComboBox();
    }

    private void BookMarksMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var window = new BookMarksWindow { Owner = this };
        if (window.ShowDialog() == true) PopulateSavedLoginsComboBox();
    }

    private void LogsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        new LogsWindow { Owner = this }.ShowDialog();
    }

    private void MapConfigureMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var window = new MapConfigureWindow { Owner = this };
        // Reloads the map with whatever key was just saved - see InitMapAsync's
        // _mapCoreInitialized fast path for why this is safe to call again rather than only
        // ever once at startup.
        if (window.ShowDialog() == true) _ = InitMapAsync();
    }

    private void SpeedMenuItem_Click(object sender, RoutedEventArgs e)
    {
        new SpeedLimitWindow { Owner = this }.ShowDialog();
    }

    // Sets the initial checkmarks on the Transfer Type / Concurrent Transfers submenus
    // from whatever was last saved - called once from the constructor, since these are
    // plain MenuItems (not bound to a settings object) and otherwise would always show
    // unchecked at startup regardless of the persisted value.
    private void InitializeTransferMenuCheckedState()
    {
        var settings = TransferSettings.Load();
        TransferTypeAutoItem.IsChecked = settings.DataType == TransferDataType.Auto;
        TransferTypeAsciiItem.IsChecked = settings.DataType == TransferDataType.Ascii;
        TransferTypeBinaryItem.IsChecked = settings.DataType == TransferDataType.Binary;

        var concurrentItems = new[]
        {
            ConcurrentTransfers1Item, ConcurrentTransfers2Item, ConcurrentTransfers3Item,
            ConcurrentTransfers4Item, ConcurrentTransfers5Item,
        };
        for (int i = 0; i < concurrentItems.Length; i++)
            concurrentItems[i].IsChecked = settings.ConcurrentTransfers == i + 1;
    }

    // IsCheckable MenuItems aren't mutually exclusive on their own (no QActionGroup
    // equivalent) - each handler below manually unchecks its siblings to fake a radio
    // group, same visual result as Mark1Ftp's QActionGroup-based Transfer Type/Concurrent
    // Transfers menus.
    private void TransferType_Click(object sender, RoutedEventArgs e)
    {
        var clicked = (MenuItem)sender;
        var type = Enum.Parse<TransferDataType>((string)clicked.Tag);
        foreach (var item in new[] { TransferTypeAutoItem, TransferTypeAsciiItem, TransferTypeBinaryItem })
            item.IsChecked = item == clicked;

        var settings = TransferSettings.Load();
        settings.DataType = type;
        TransferSettings.Save(settings);
    }

    private void ConcurrentTransfers_Click(object sender, RoutedEventArgs e)
    {
        var clicked = (MenuItem)sender;
        int count = int.Parse((string)clicked.Tag);
        var concurrentItems = new[]
        {
            ConcurrentTransfers1Item, ConcurrentTransfers2Item, ConcurrentTransfers3Item,
            ConcurrentTransfers4Item, ConcurrentTransfers5Item,
        };
        foreach (var item in concurrentItems) item.IsChecked = item == clicked;

        var settings = TransferSettings.Load();
        settings.ConcurrentTransfers = count;
        TransferSettings.Save(settings);
    }

    // Populates the Quick Connect dropdown at startup (the login bar is always visible,
    // there's no "opening the flyout" moment to do this at anymore) - called once from
    // the constructor. Auto-selects the most recent entry (see
    // RemoteCredentialStore.SaveOrUpdate's most-recent-first ordering) for convenience,
    // same as before, while still letting the user pick a different saved one.
    private void PopulateSavedLoginsComboBox()
    {
        var saved = RemoteCredentialStore.LoadAll();
        SavedLoginsComboBox.ItemsSource = saved;
        SavedLoginsComboBox.SelectedIndex = saved.Count > 0 ? 0 : -1;
    }

    // PasswordBox deliberately doesn't support binding its Password property (security),
    // so the eye-toggle TextBox mirror only gets copies at the moments below rather than
    // being kept continuously in sync - CurrentPassword/SetCurrentPassword always read/
    // write through whichever one is actually visible right now.
    private string CurrentPassword =>
        ShowPasswordToggle.IsChecked == true ? FtpPasswordVisibleBox.Text : FtpPasswordBox.Password;

    private void SetCurrentPassword(string password)
    {
        FtpPasswordBox.Password = password;
        FtpPasswordVisibleBox.Text = password;
    }

    private void ShowPasswordToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (ShowPasswordToggle.IsChecked == true)
        {
            FtpPasswordVisibleBox.Text = FtpPasswordBox.Password;
            FtpPasswordBox.Visibility = Visibility.Collapsed;
            FtpPasswordVisibleBox.Visibility = Visibility.Visible;
        }
        else
        {
            FtpPasswordBox.Password = FtpPasswordVisibleBox.Text;
            FtpPasswordVisibleBox.Visibility = Visibility.Collapsed;
            FtpPasswordBox.Visibility = Visibility.Visible;
        }
    }

    private void SavedLoginsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SavedLoginsComboBox.SelectedItem is not SavedRemoteCredentials saved) return;

        FtpHostBox.Text = saved.Host;
        FtpPortBox.Text = saved.Port.ToString();
        FtpUsernameBox.Text = saved.Username;
        // Decrypts to "" (not left as whatever was previously typed) when it can't be
        // decrypted, same as the old single-saved-login prefill's intent - a failed
        // decrypt means "re-enter the password," not "keep showing someone else's."
        SetCurrentPassword(RemoteCredentialStore.TryDecryptPassword(saved) ?? "");
    }

    private void ShowFtpLoginError(string message)
    {
        FtpLoginStatusText.Text = message;
        FtpLoginStatusText.Visibility = Visibility.Visible;
    }

    private async void FtpConnect_Click(object sender, RoutedEventArgs e)
    {
        // The button doubles as Disconnect once connected, rather than needing a separate
        // button - it's the only disconnect control now (see RemoteDisconnect_Click).
        if (_remoteClient != null)
        {
            RemoteDisconnect_Click(sender, e);
            return;
        }

        FtpLoginStatusText.Visibility = Visibility.Collapsed;

        string host = FtpHostBox.Text.Trim();
        string username = FtpUsernameBox.Text.Trim();
        string password = CurrentPassword;
        if (host.Length == 0) { ShowFtpLoginError("Enter a hostname."); return; }
        if (!int.TryParse(FtpPortBox.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            ShowFtpLoginError("Port must be a number between 1 and 65535.");
            return;
        }

        // No protocol picker - port 22 is SSH/SFTP, anything else is FTP (whether that FTP
        // connection ends up encrypted (FTPS) is auto-negotiated based on whether the
        // server offers a certificate - see FtpRemoteClient.ConnectAsync's AutoConnect()).
        var protocol = port == 22 ? RemoteProtocol.Sftp : RemoteProtocol.Ftp;

        FtpConnectButton.IsEnabled = false;
        ShowStatus($"Connecting to {host}...");

        var client = RemoteFileClientFactory.Create(protocol);
        try
        {
            await client.ConnectAsync(host, port, username, password);
        }
        catch (Exception ex)
        {
            client.Dispose();
            ConnectionStatusLight.Fill = Brushes.Red;
            ConnectionStatusLight.ToolTip = "Not connected";
            // A connect timeout (see RemoteFileClient's ConnectTimeout/ConnectionInfo.
            // Timeout) most often means the port/protocol combination is wrong - e.g.
            // SFTP picked for a host that only speaks FTP - rather than the server being
            // generally unreachable, so say so rather than just surfacing the raw
            // exception text.
            bool looksLikeTimeout = ex.GetType().Name.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("milliseconds", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("establish", StringComparison.OrdinalIgnoreCase) ||
                ex is TimeoutException || ex is System.Net.Sockets.SocketException;
            string hint = looksLikeTimeout
                ? $" This often means port {port} isn't actually " +
                  $"{(protocol == RemoteProtocol.Sftp ? "SFTP" : "FTP")} on this server - double-check the port."
                : "";
            ShowFtpLoginError($"Could not connect: {ex.Message}{hint}");
            ShowStatus("");
            FtpConnectButton.IsEnabled = true;
            ConnectionLogStore.Append(new ConnectionLogEntry
            {
                Timestamp = DateTime.Now, Protocol = protocol, Host = host, Port = port,
                Username = username, Success = false, Message = ex.Message,
            });
            return;
        }
        FtpConnectButton.IsEnabled = true;

        _remoteClient = client;
        _remoteProtocol = protocol;
        // The primary connection (_remoteClient) is reserved for browsing/listing only from
        // here on - every upload worker clones its OWN dedicated connection, never this one.
        _uploadQueue.Configure(() => _remoteClient!.CloneAsync(), () => TransferSettings.Load().ConcurrentTransfers);
        // A fresh connection is a fresh FTP session - the cumulative tally at the bottom
        // of the FTP tab starts over, rather than carrying a total across unrelated sites.
        _uploadQueue.ResetSessionTally();
        UpdateUploadSessionTallyText();
        if (RememberLoginCheckBox.IsChecked == true)
        {
            RemoteCredentialStore.SaveOrUpdate(protocol, host, port, username, password);
            // PopulateSavedLoginsComboBox was previously only ever called once, from the
            // constructor - a login saved during the running session never appeared in
            // the dropdown until the app was restarted. Refresh it now so it shows up
            // immediately.
            PopulateSavedLoginsComboBox();
        }

        ConnectionStatusLight.Fill = Brushes.LimeGreen;
        ConnectionStatusLight.ToolTip = $"Connected to {host}";
        FtpConnectButton.Content = "Disconnect";
        RemoteProtocolText.Text = protocol == RemoteProtocol.Sftp ? "SFTP" : "FTP";

        if (client.IsSecure)
        {
            SecurityIndicatorText.Text = "\U0001F512"; // lock emoji
            SecurityIndicatorText.Foreground = Brushes.DarkGreen;
            SecurityIndicatorText.ToolTip = protocol == RemoteProtocol.Sftp
                ? "Connection is encrypted (SFTP/SSH)."
                : "Connection is encrypted (FTPS) - a certificate was offered and used.";
        }
        else
        {
            SecurityIndicatorText.Text = "⚠ UNENCRYPTED";
            SecurityIndicatorText.Foreground = Brushes.Red;
            SecurityIndicatorText.ToolTip = "No certificate was offered by this server - " +
                "this connection (including the password just sent) is in the open, not encrypted.";
        }
        SecurityIndicatorText.Visibility = Visibility.Visible;
        UpdateUploadArrowState();

        ConnectionLogStore.Append(new ConnectionLogEntry
        {
            Timestamp = DateTime.Now, Protocol = protocol, Host = host, Port = port, Username = username,
            Success = true, Message = client.IsSecure ? "Connected (encrypted)." : "Connected (unencrypted).",
        });

        // Switches to the FTP tab so the user immediately sees the connection succeed -
        // the Exif Tags tab stays fully intact underneath, just a click away, rather than
        // being hidden for the duration of the connection like before.
        RightPanelTabControl.SelectedItem = FtpTabItem;
        RemoteListBox.ItemsSource = RemoteEntries;

        // Navigates straight to this login's Default Path (File>Servers) if one is saved,
        // regardless of whether "remember this login" is checked on THIS connect attempt -
        // same behavior as Mark1Ftp's own Default Path field. RemoteNavigateAsync already
        // surfaces its own clear error if the saved path no longer exists, rather than
        // silently falling back to root.
        var savedMatch = RemoteCredentialStore.LoadAll().FirstOrDefault(c =>
            c.Protocol == protocol &&
            string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) &&
            c.Port == port &&
            string.Equals(c.Username, username, StringComparison.Ordinal));
        await RemoteNavigateAsync(!string.IsNullOrWhiteSpace(savedMatch?.DefaultPath) ? savedMatch!.DefaultPath : "/");
        ShowStatus($"Connected to {host}.");
    }

    // Returns whether navigation actually succeeded - used by the typed-path Enter handler
    // (RemotePathEditBox_KeyDown) to decide whether to revert to breadcrumb view (success)
    // or leave the edit box showing the bad path alongside its error (failure), rather than
    // silently discarding what was typed - same reasoning as Mark1Ftp's own navigateTo().
    private async Task<bool> RemoteNavigateAsync(string path)
    {
        if (_remoteClient == null) return false;

        RemoteStatusText.Visibility = Visibility.Collapsed;
        List<RemoteEntry> entries;
        await _remoteClientGate.WaitAsync();
        try
        {
            entries = await _remoteClient.ListDirectoryAsync(path);
        }
        catch (Exception ex)
        {
            RemoteStatusText.Text = $"Could not list \"{path}\": {ex.Message}";
            RemoteStatusText.Visibility = Visibility.Visible;
            return false;
        }
        finally
        {
            _remoteClientGate.Release();
        }

        _remotePath = path;
        UpdateRemotePathBreadcrumb(path);

        RemoteEntries.Clear();
        if (path != "/") RemoteEntries.Add(RemoteEntryItem.ParentDirectory());
        foreach (var entry in entries)
            RemoteEntries.Add(RemoteEntryItem.FromEntry(entry));
        return true;
    }

    private bool _remoteRefreshInFlight;
    private bool _remoteRefreshQueued;

    // Re-lists the currently browsed directory, coalescing overlapping requests into at
    // most one extra follow-up run - used to refresh the listing as EACH file in a
    // multi-file upload lands (rather than only once at the very end), without a burst of
    // near-simultaneous completions (several parallel connections finishing within
    // milliseconds of each other) piling up redundant concurrent re-lists. Everything
    // here runs on the UI thread (all callers resume there via await), so these plain
    // bools are enough - no actual lock needed.
    private async Task RequestRemoteRefreshAsync()
    {
        if (_remoteRefreshInFlight) { _remoteRefreshQueued = true; return; }

        _remoteRefreshInFlight = true;
        try
        {
            do
            {
                _remoteRefreshQueued = false;
                await RemoteNavigateAsync(_remotePath);
            } while (_remoteRefreshQueued);
        }
        finally
        {
            _remoteRefreshInFlight = false;
        }
    }

    private static string CombineRemotePath(string basePath, string name)
    {
        string trimmed = basePath.TrimEnd('/');
        return (trimmed.Length == 0 ? "" : trimmed) + "/" + name;
    }

    private static string RemoteParentPath(string path)
    {
        string trimmed = path.TrimEnd('/');
        int lastSlash = trimmed.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : trimmed[..lastSlash];
    }

    private async void RemoteListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RemoteListBox.SelectedItem is not RemoteEntryItem item) return;
        await RemoteNavigateToItemAsync(item);
    }

    private async Task RemoteNavigateToItemAsync(RemoteEntryItem item)
    {
        if (!item.IsDirectory) return;
        string target = item.Name == ".." ? RemoteParentPath(_remotePath) : CombineRemotePath(_remotePath, item.Name);
        await RemoteNavigateAsync(target);
    }

    // Builds the clickable path breadcrumb - each segment (and a leading root "/") is its
    // own Hyperlink that navigates to that segment's cumulative path when clicked, e.g.
    // clicking "website" in "/public_html/website/uploads/pending" navigates to
    // "/public_html/website".
    private void UpdateRemotePathBreadcrumb(string path)
    {
        RemotePathText.Inlines.Clear();

        var rootLink = new Hyperlink(new Run("/")) { Tag = "/" };
        rootLink.Click += RemotePathSegment_Click;
        RemotePathText.Inlines.Add(rootLink);

        string cumulative = "";
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            cumulative += "/" + segment;
            var link = new Hyperlink(new Run(segment)) { Tag = cumulative };
            link.Click += RemotePathSegment_Click;
            RemotePathText.Inlines.Add(link);
            RemotePathText.Inlines.Add(new Run("/"));
        }
    }

    private async void RemotePathSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Hyperlink { Tag: string path }) await RemoteNavigateAsync(path);
    }

    // Clicking an actual breadcrumb segment already routed through
    // RemotePathSegment_Click above and marked the event handled (Hyperlink.Click sets
    // e.Handled on the way up) - this only fires for a click that fell through to blank
    // space past the segments, same trigger Mark1Ftp's own address bar uses.
    private void RemotePathText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        RemotePathEditBox.Text = _remotePath;
        RemotePathText.Visibility = Visibility.Collapsed;
        RemotePathEditBox.Visibility = Visibility.Visible;
        RemotePathEditBox.Focus();
        RemotePathEditBox.SelectAll();
    }

    private void ExitRemotePathEditMode()
    {
        RemotePathEditBox.Visibility = Visibility.Collapsed;
        RemotePathText.Visibility = Visibility.Visible;
    }

    private async void RemotePathEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string typed = RemotePathEditBox.Text.Trim();
            if (typed.Length == 0) typed = "/";
            bool ok = await RemoteNavigateAsync(typed);
            if (ok) ExitRemotePathEditMode();
            // On failure, stay in edit mode with what was typed still showing - the error
            // itself already appears in RemoteStatusText below.
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ExitRemotePathEditMode();
        }
    }

    private void RemotePathEditBox_LostFocus(object sender, RoutedEventArgs e) => ExitRemotePathEditMode();

    private void RemoteDisconnect_Click(object sender, RoutedEventArgs e)
    {
        // Each worker's connection is its own dedicated clone (never the primary), so they
        // don't need the primary to still be open to fail cleanly - but a queue still
        // churning away against a session the user just explicitly disconnected from would
        // be confusing, so stop it outright rather than leaving it running invisibly.
        _uploadQueue.Stop();
        UpdateUploadQueueButtons();
        _remoteClient?.Dispose();
        _remoteClient = null;
        RemoteEntries.Clear();
        RemoteListBox.ItemsSource = null;
        SecurityIndicatorText.Visibility = Visibility.Collapsed;
        UpdateUploadArrowState();

        ConnectionStatusLight.Fill = Brushes.Red;
        ConnectionStatusLight.ToolTip = "Not connected";
        FtpConnectButton.Content = "Connect";
        RightPanelTabControl.SelectedItem = ExifTabItem;
        ShowStatus("Disconnected.");
    }

    // Right-clicking a row doesn't select it by default in a ListView, so without this the
    // context menu would act on whatever was selected before (or nothing) rather than the
    // item actually under the cursor.
    private void RemoteListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject) is { } row)
        {
            // Right-clicking a row that's already part of a multi-selection keeps the whole
            // selection (so Delete acts on everything highlighted, not just the one row
            // under the cursor) - only collapses to just this row when it wasn't already
            // selected, same convention Explorer uses.
            if (!row.IsSelected) row.IsSelected = true;
        }
    }

    private async void RemoteCreateFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteClient == null) return;

        var dialog = new RemoteRenameWindow("", "New Folder", "Folder name:") { Owner = this };
        if (dialog.ShowDialog() != true) return;

        string path = CombineRemotePath(_remotePath, dialog.ResultNewName);
        await _remoteClientGate.WaitAsync();
        try
        {
            await _remoteClient.CreateDirectoryAsync(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not create folder \"{dialog.ResultNewName}\": {ex.Message}", "New Folder", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            _remoteClientGate.Release();
        }

        await RequestRemoteRefreshAsync();
    }

    private async void RemoteRename_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteClient == null || RemoteListBox.SelectedItem is not RemoteEntryItem item || item.Name == "..") return;

        var dialog = new RemoteRenameWindow(item.Name) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultNewName == item.Name) return;

        string path = CombineRemotePath(_remotePath, item.Name);
        await _remoteClientGate.WaitAsync();
        try
        {
            await _remoteClient.RenameAsync(path, dialog.ResultNewName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not rename \"{item.Name}\": {ex.Message}", "Rename", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            _remoteClientGate.Release();
        }

        await RequestRemoteRefreshAsync();
    }

    private async void RemoteDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteClient == null) return;

        // Acts on every highlighted row, not just RemoteListBox.SelectedItem (which only
        // ever reflects the LAST one) - ".." (the up-navigation row) is never a real
        // deletable entry even if somehow selected.
        var items = RemoteListBox.SelectedItems.Cast<RemoteEntryItem>().Where(i => i.Name != "..").ToList();
        if (items.Count == 0) return;

        string message = items.Count == 1
            ? $"Delete {(items[0].IsDirectory ? "folder" : "file")} \"{items[0].Name}\"?"
            : $"Delete these {items.Count} selected items?\n\n" + string.Join("\n", items.Select(i => i.Name));
        var confirm = MessageBox.Show(this, message, "Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var errors = new List<string>();
        await _remoteClientGate.WaitAsync();
        try
        {
            foreach (var item in items)
            {
                string path = CombineRemotePath(_remotePath, item.Name);
                try
                {
                    await _remoteClient.DeleteAsync(path, item.IsDirectory);
                }
                catch (Exception ex)
                {
                    errors.Add($"{item.Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            _remoteClientGate.Release();
        }

        if (errors.Count > 0)
            MessageBox.Show(this, "Some items could not be deleted:\n" + string.Join("\n", errors), "Delete", MessageBoxButton.OK, MessageBoxImage.Error);

        await RequestRemoteRefreshAsync();
    }

    private void RemoteListBox_DragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void RemoteListBox_Drop(object sender, DragEventArgs e)
    {
        if (_remoteClient == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
        // Only regular files - a dropped folder path can't be uploaded as-is.
        var localFiles = paths.Where(File.Exists).ToList();
        if (localFiles.Count == 0) return;
        // Safe to call even while the queue is already running - see UploadQueueManager's
        // own class comment for why (this used to start a SECOND overlapping worker pool
        // that reused the primary connection, which is exactly what caused the "adding
        // more files breaks the upload" and "500 Unknown Command" bugs).
        _uploadQueue.Enqueue(localFiles, _remotePath);
        UpdateUploadQueueButtons();
    }

    // Same upload entry point as dragging files onto the remote pane (RemoteListBox_Drop),
    // just triggered from the file list's own selection instead of a drag-drop gesture -
    // see UploadArrowButton in MainWindow.xaml, shown only once connected (see
    // UpdateUploadArrowState).
    private void UploadArrowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteClient == null) return;
        var localFiles = SelectedEntries.Select(f => f.FilePath).ToList();
        if (localFiles.Count == 0) return;
        _uploadQueue.Enqueue(localFiles, _remotePath);
        UpdateUploadQueueButtons();
        // Brings the FTP tab into view so the upload that was just started is actually
        // visible, same as connecting already does - clicking the arrow is itself a "send
        // these to the FTP tab" action.
        RightPanelTabControl.SelectedItem = FtpTabItem;
    }

    // Visible only once FTP/SFTP is actually connected (FtpConnect_Click/
    // RemoteDisconnect_Click); enabled only when the file list has something selected to
    // send - a visible-but-inert arrow when nothing is selected would be confusing.
    private void UpdateUploadArrowState()
    {
        UploadArrowButton.Visibility = _remoteClient != null ? Visibility.Visible : Visibility.Collapsed;
        UploadArrowButton.IsEnabled = FileListBox.SelectedItems.Count > 0;
    }

    private readonly UploadQueueManager _uploadQueue = new();

    private void InitUploadQueue()
    {
        UploadProgressListView.ItemsSource = _uploadQueue.Items;
        UpdateUploadSessionTallyText();
        _uploadQueue.ItemFinished += async () =>
        {
            await RequestRemoteRefreshAsync();
            UpdateUploadQueueButtons();
            UpdateUploadSessionTallyText();
        };
        _uploadQueue.Settled += (done, errored, canceled, skipped) =>
        {
            UpdateUploadQueueButtons();
            // Nothing to report if the queue settled empty (e.g. right after Stop cleared
            // it) - only actual outcomes matter for this summary.
            if (done == 0 && errored == 0 && canceled == 0 && skipped == 0) return;

            ShowStatus($"Upload queue finished: {done} done, {errored} error(s), {canceled} canceled, {skipped} skipped.");
            // Session tally is already current - every ItemFinished (which always fires
            // before this) keeps it live-updated, including for the very last item.
            // Kept deliberately brief - which files/why is already visible at a glance in
            // the upload panel itself (now a third of the FTP tab, see MainWindow.xaml),
            // so the popup doesn't need to repeat per-file detail.
            MessageBox.Show(this, "The FTP upload is complete.",
                "Transfer Complete", MessageBoxButton.OK,
                errored == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        };
        _uploadQueue.ConflictPrompt = fileName =>
        {
            var dlg = new UploadConflictWindow(fileName) { Owner = this };
            dlg.ShowDialog();
            return Task.FromResult(dlg.Result);
        };
    }

    // Cumulative across the whole connected session (see UploadQueueManager.
    // SessionUploadedCount/SessionFailedCount - NOT reset by a fresh batch clearing the
    // per-file list), shown as a persistent line at the very bottom of the FTP tab so the
    // user can see a running total without it ever being cleared alongside file rows.
    private void UpdateUploadSessionTallyText()
    {
        UploadSessionTallyText.Text = _uploadQueue.SessionFailedCount == 0
            ? $"Session total: {_uploadQueue.SessionUploadedCount} file(s) uploaded."
            : $"Session total: {_uploadQueue.SessionUploadedCount} file(s) uploaded, {_uploadQueue.SessionFailedCount} failed.";
    }

    private void UpdateUploadQueueButtons()
    {
        bool running = _uploadQueue.State == UploadQueueState.Running;
        bool paused = _uploadQueue.State == UploadQueueState.Paused;
        UploadPauseButton.IsEnabled = running;
        UploadResumeButton.IsEnabled = paused;
        UploadStopButton.IsEnabled = running || paused;
        UploadRetryFailedButton.IsEnabled = _uploadQueue.HasFailedItems;
    }

    private void UploadPauseButton_Click(object sender, RoutedEventArgs e)
    {
        _uploadQueue.Pause();
        UpdateUploadQueueButtons();
    }

    private void UploadResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _uploadQueue.Resume();
        UpdateUploadQueueButtons();
    }

    private void UploadStopButton_Click(object sender, RoutedEventArgs e)
    {
        _uploadQueue.Stop();
        UpdateUploadQueueButtons();
    }

    private void UploadRetryFailedButton_Click(object sender, RoutedEventArgs e)
    {
        _uploadQueue.RetryFailed();
        UpdateUploadQueueButtons();
    }

    // --- Map ---

    private bool _mapReady;
    private string? _pendingMapScript;

    // Set once the WebView2 core + event handlers are wired up (the one-time part of
    // InitMapAsync below) - lets a later call (File>Map>Configure saving a new/changed key)
    // just reload the already-initialized view instead of re-subscribing every handler a
    // second time, which would otherwise fire each of them twice per event from then on.
    private bool _mapCoreInitialized;

    // True for the whole span of the one-time setup below (EnsureCoreWebView2Async through
    // the first Navigate) - guards against a reentrant call (e.g. Configure's Save firing
    // moments after app startup, before the constructor's own initial InitMapAsync call has
    // finished) racing it and double-subscribing every event handler. A call that arrives
    // during this window just no-ops rather than queuing its own reload - safe, because the
    // in-flight setup's own NavigationCompleted handler already re-reads the key fresh from
    // disk when it fires, so it picks up whatever Save just wrote without needing to be told.
    private bool _mapInitInProgress;

    // map.html (Google Maps - needs a configured key, but also geocodes filename-guessed
    // place names via Google's Geocoder) when a key is configured; map_free.html
    // (OpenStreetMap tiles via a locally-bundled Leaflet, no key needed, real GPS pins only -
    // see that file's own comment for why filename-guessed pins aren't supported there)
    // otherwise. Re-evaluated on every reload (not just the first navigation), so adding a
    // key via File>Map>Configure switches a currently-free map over to the Google one live.
    private static string CurrentMapPageUrl =>
        GoogleMapsApiKeyStore.TryRead() != null ? "https://map.local/map.html" : "https://map.local/map_free.html";

    private async Task InitMapAsync()
    {
        try
        {
            if (_mapCoreInitialized)
            {
                // Already wired up from an earlier call - just reload, possibly switching
                // between map.html/map_free.html if the key situation changed since.
                MapView.CoreWebView2.Navigate(CurrentMapPageUrl);
                return;
            }

            if (_mapInitInProgress) return;
            _mapInitInProgress = true;

            string mapAssetsDir = Path.Combine(AppContext.BaseDirectory, "MapAssets");
            await MapView.EnsureCoreWebView2Async();

            // Served from a local virtual host (MapAssets\*, bundled with the app) rather
            // than NavigateToString - a real origin behaves more predictably in WebView2,
            // and lets map.html/map_free.html reference local sibling assets (Leaflet's own
            // JS/CSS/images) with plain relative-feeling URLs. Markers are updated afterward
            // in place via ExecuteScriptAsync (setMarkers) rather than re-navigating, so the
            // user's pan/zoom isn't reset every time the file selection changes.
            MapView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "map.local", mapAssetsDir, CoreWebView2HostResourceAccessKind.Allow);

            MapView.CoreWebView2.WebMessageReceived += MapView_WebMessageReceived;

            MapView.NavigationCompleted += (_, _) =>
            {
                // Only map.html needs a script injected (its own markup has no key baked
                // in, by design - see its own comment); map_free.html already loaded
                // everything it needs (Leaflet + inline script) directly in its own <script>
                // tags, nothing to inject.
                string? currentKey = GoogleMapsApiKeyStore.TryRead();
                if (currentKey != null)
                {
                    string loadGoogle =
                        "var s=document.createElement('script');" +
                        $"s.src='https://maps.googleapis.com/maps/api/js?key={currentKey}&callback=initMap';" +
                        "document.head.appendChild(s);";
                    _ = MapView.CoreWebView2.ExecuteScriptAsync(loadGoogle);
                }

                _mapReady = true;
                if (_pendingMapScript != null)
                {
                    string script = _pendingMapScript;
                    _pendingMapScript = null;
                    _ = MapView.CoreWebView2.ExecuteScriptAsync(script);
                }
            };
            MapView.CoreWebView2.Navigate(CurrentMapPageUrl);
            _mapCoreInitialized = true;
            _mapInitInProgress = false;
            MapView.Visibility = Visibility.Visible;
            MapUnavailableText.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Most likely the WebView2 Runtime isn't installed - degrade gracefully
            // rather than crashing the whole app over an optional feature.
            _mapInitInProgress = false;
            MapView.Visibility = Visibility.Collapsed;
            MapUnavailableText.Visibility = Visibility.Visible;
        }
    }

    private record MapMessage(string? Type, double Lat, double Lng, string? Name);

    // Fired when map.html posts a message back to C# - either clicking open map area
    // (sets GPSLatitude/GPSLongitude on every selected file, after confirmation) or
    // clicking an existing pin (selects that file in the list instead).
    private void MapView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        MapMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<MapMessage>(e.WebMessageAsJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return;
        }
        if (msg == null) return;

        if (msg.Type == "selectFile")
        {
            if (msg.Name == null) return;
            var match = Files.FirstOrDefault(f => f.FileName == msg.Name);
            if (match == null) return;

            FileListBox.SelectedItem = match;
            FileListBox.ScrollIntoView(match);
            return;
        }

        if (msg.Type != "setLocation") return;
        HandleMapSetLocation(msg.Lat, msg.Lng);
    }

    private void HandleMapSetLocation(double lat, double lng)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0)
        {
            ShowStatus("Select a file first to set its location from the map.");
            return;
        }

        string latText = lat.ToString(CultureInfo.InvariantCulture);
        string lonText = lng.ToString(CultureInfo.InvariantCulture);
        bool onlyFillEmpty = OnlyFillEmptyCheckBox.IsChecked == true;

        // A map click sets both Latitude and Longitude together - only treat a file as
        // "already has a value" (and thus skip it) if it already has BOTH, so a file with
        // just one of the two still gets completed rather than left half-set.
        bool WouldSkip(FileEntry entry) =>
            onlyFillEmpty && EntryHasValue(entry, ExifTag.GPSLatitude) && EntryHasValue(entry, ExifTag.GPSLongitude);

        int toChange = targets.Count(e => !WouldSkip(e));
        if (toChange == 0)
        {
            ShowStatus($"Set location: all {targets.Count} selected file(s) already had a location - none changed.");
            return;
        }

        var result = MessageBox.Show(this,
            toChange > 1
                ? $"Set location to {lat:0.######}, {lng:0.######} for {toChange} selected file(s)?"
                : $"Set location to {lat:0.######}, {lng:0.######}?",
            "Confirm location change", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        var errors = new List<string>();
        int applied = 0;
        int skipped = 0;
        var undoEntries = new List<(FileEntry Entry, List<TagSnapshot> Snapshots)>();

        foreach (var entry in targets)
        {
            if (WouldSkip(entry))
            {
                skipped++;
                continue;
            }

            try
            {
                var snapshots = new List<TagSnapshot>
                {
                    CaptureTag(entry, ExifTag.GPSLatitude), CaptureTag(entry, ExifTag.GPSLatitudeRef),
                    CaptureTag(entry, ExifTag.GPSLongitude), CaptureTag(entry, ExifTag.GPSLongitudeRef),
                };

                var (latProp, latRef) = PropertyBuilder.BuildGpsCoordinate(ExifTag.GPSLatitude, latText);
                var (lonProp, lonRef) = PropertyBuilder.BuildGpsCoordinate(ExifTag.GPSLongitude, lonText);
                entry.Image.Properties.Set(latProp);
                entry.Image.Properties.Set(latRef);
                entry.Image.Properties.Set(lonProp);
                entry.Image.Properties.Set(lonRef);
                entry.IsDirty = true;

                SaveWithRetry(entry);
                entry.IsDirty = false;
                entry.RefreshGpsStatus();
                entry.RefreshFileMetadata();
                applied++;
                undoEntries.Add((entry, snapshots));
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        PushUndo("map location change", undoEntries);

        RefreshCurrentTags();
        UpdateMap();

        ShowStatus(targets.Count > 1
            ? $"Set location to {lat:0.######}, {lng:0.######} for {applied} of {targets.Count} file(s)."
                + (skipped > 0 ? $" ({skipped} already had a location, skipped)" : "")
            : $"Set location to {lat:0.######}, {lng:0.######}.");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems:\n" + string.Join("\n", errors),
                "Set location errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // Reads both GPSLatitude and GPSLongitude together (applying each one's Ref sign)
    // so the map can plot a single point per file - FormatGpsDecimal (used by the tag
    // grid) only ever handles one of the two tags at a time.
    internal static bool TryGetGpsPoint(FileEntry entry, out double lat, out double lon)
    {
        lat = lon = 0;
        var props = entry.Image.Properties;
        if (!props.Contains(ExifTag.GPSLatitude) || !props.Contains(ExifTag.GPSLongitude)) return false;

        try
        {
            lat = PropertyBuilder.ToDecimalDegrees(props.Get(ExifTag.GPSLatitude));
            if (props.Contains(ExifTag.GPSLatitudeRef) &&
                NormalizeRefValue(ExifTag.GPSLatitudeRef, props.Get(ExifTag.GPSLatitudeRef).ToString() ?? "") == "S")
                lat = -lat;

            lon = PropertyBuilder.ToDecimalDegrees(props.Get(ExifTag.GPSLongitude));
            if (props.Contains(ExifTag.GPSLongitudeRef) &&
                NormalizeRefValue(ExifTag.GPSLongitudeRef, props.Get(ExifTag.GPSLongitudeRef).ToString() ?? "") == "W")
                lon = -lon;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateMap()
    {
        var points = new List<object>();
        var guesses = new List<object>();

        foreach (var entry in SelectedEntries)
        {
            if (TryGetGpsPoint(entry, out double lat, out double lon))
            {
                points.Add(new { Lat = lat, Lon = lon, Name = entry.FileName });
                continue;
            }

            // No GPS EXIF data - fall back to guessing a place name from the filename
            // itself (e.g. "_Bomoseen_Vermont_Vt_002.CR3" -> "Bomoseen Vermont Vt"), which
            // map.html geocodes client-side via Google's Geocoder and shows as a distinct
            // orange pin if it finds a match, so it's never mistaken for a real GPS fix.
            string? query = GuessLocationQuery(entry.FileName);
            if (query != null)
                guesses.Add(new { Name = entry.FileName, Query = query });
        }

        string script = $"setMarkers({JsonSerializer.Serialize(points)}, {JsonSerializer.Serialize(guesses)})";

        if (_mapReady && MapView.CoreWebView2 != null)
            _ = MapView.CoreWebView2.ExecuteScriptAsync(script);
        else
            _pendingMapScript = script;
    }

    // Camera-generated filename noise that should never be sent to the geocoder as part
    // of a place-name guess, even though these tokens contain no digits themselves (the
    // digit-stripping pass in GuessLocationQuery wouldn't catch them on its own).
    private static readonly HashSet<string> LocationGuessStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "IMG", "DSC", "DSCN", "DCIM", "PXL", "GOPR", "MOV", "VID", "RAW",
        "EDIT", "EDITED", "FINAL", "COPY", "EXPORT", "PHOTO", "PIC", "PICTURE",
    };

    // Turns a filename into a candidate geocoder query, or null if nothing looks like a
    // place name. Strategy: split into individual words on underscores/dashes/commas/
    // whitespace (anything a human would use as a word separator - not just "_"/"-",
    // since a filename like "Bald Eagle, Glen Lake, Vt 2015-012" uses plain spaces and
    // commas between words and only has a dash glued onto the trailing date/sequence
    // number), drop any WORD containing a digit (camera sequence numbers like "V7A8532",
    // "002", or a trailing year like "2015") and known camera-noise words, and geocode
    // whatever text words remain. Splitting word-by-word first (rather than splitting on
    // "-"/"_" only) matters: a coarser split previously bundled a whole phrase together
    // with an attached number into one token, so the digit in the number caused the
    // entire token - place name included - to be dropped. Deliberately conservative - an
    // all-numeric/camera-prefix filename (the common case) yields no query at all rather
    // than burning a geocode call on noise.
    private static string? GuessLocationQuery(string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        var tokens = name.Split(new[] { '_', '-', ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.Any(char.IsDigit))
            .Where(t => !LocationGuessStopWords.Contains(t))
            .ToList();

        if (tokens.Count == 0) return null;
        return string.Join(" ", tokens);
    }

    // Shows a status message with a brief colored flash that fades out, so an
    // auto-save notification actually catches the eye instead of blending into
    // plain text at the bottom of the window.
    private void ShowStatus(string message)
    {
        StatusText.Text = message;

        var flashBrush = new SolidColorBrush(Color.FromArgb(255, 180, 235, 150));
        StatusText.Background = flashBrush;

        var fade = new ColorAnimation
        {
            From = Color.FromArgb(255, 180, 235, 150),
            To = Colors.Transparent,
            Duration = TimeSpan.FromSeconds(1.5),
            BeginTime = TimeSpan.FromSeconds(0.3)
        };
        flashBrush.BeginAnimation(SolidColorBrush.ColorProperty, fade);
    }

    // All currently selected files in the list, in list order (first selected = template
    // shown in the tag grid). Tag edits/adds/removals apply to every entry in this set.
    // Ordered by the CURRENT sorted view (see FileListColumnHeader_Click), not Files' own
    // raw insertion order - otherwise "first selected" would silently stop matching what's
    // actually on top visually the moment the list is sorted by Name/Modified.
    private List<FileEntry> SelectedEntries
    {
        get
        {
            var visualOrder = CollectionViewSource.GetDefaultView(Files).Cast<FileEntry>().ToList();
            return FileListBox.SelectedItems.Cast<FileEntry>().OrderBy(f => visualOrder.IndexOf(f)).ToList();
        }
    }

    // --- File list management ---

    // Toggles ascending/descending on a repeat click of the same column - standard
    // Explorer-style behavior. Only Name and Modified are sortable per explicit request;
    // clicking any other column header (Size/Type/GPS/the thumbnail column) is a no-op.
    // Sorts the ListView's VIEW only (CollectionViewSource), never reorders Files itself -
    // nothing else in this app (drag-drop order, undo, etc.) should be affected by what the
    // user happens to have the list sorted by at the moment.
    private void FileListColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || column.Header is not string headerText)
            return;

        string? sortProperty = headerText switch
        {
            "Name" => nameof(FileEntry.FileName),
            "Modified" => nameof(FileEntry.LastModifiedText),
            _ => null,
        };
        if (sortProperty == null) return;

        var view = CollectionViewSource.GetDefaultView(Files);
        var existing = view.SortDescriptions.FirstOrDefault();
        ListSortDirection direction = existing.PropertyName == sortProperty && existing.Direction == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;

        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(sortProperty, direction));
    }

    // Shows the folder the loaded files live in, as a clickable breadcrumb - same visual
    // pattern as the FTP panel's path, but there's no "current directory being browsed"
    // concept here since files are loaded individually (possibly from more than one
    // folder). If every loaded file shares one folder, that folder is shown; otherwise the
    // deepest folder common to all of them is shown instead of nothing.
    private void RecomputeLocalPathBreadcrumb()
    {
        if (Files.Count == 0)
        {
            UpdateLocalPathBreadcrumb("");
            return;
        }

        var directories = Files
            .Select(f => Path.GetDirectoryName(f.FilePath) ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        UpdateLocalPathBreadcrumb(directories.Count == 1 ? directories[0] : CommonDirectory(directories));
    }

    private static string CommonDirectory(List<string> directories)
    {
        var segmentLists = directories
            .Select(d => d.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            .ToList();

        int minLength = segmentLists.Min(s => s.Length);
        var common = new List<string>();
        for (int i = 0; i < minLength; i++)
        {
            string segment = segmentLists[0][i];
            if (!segmentLists.All(s => string.Equals(s[i], segment, StringComparison.OrdinalIgnoreCase))) break;
            common.Add(segment);
        }

        return common.Count == 0 ? "" : string.Join(Path.DirectorySeparatorChar, common);
    }

    // Whatever UpdateLocalPathBreadcrumb last rendered - remembered so
    // LocalPathText_MouseLeftButtonDown has something to pre-fill LocalPathEditBox with
    // (mirrors _remotePath's role on the FTP side, just without a live "current directory"
    // backing it).
    private string _localDisplayedPath = "";

    private void UpdateLocalPathBreadcrumb(string path)
    {
        _localDisplayedPath = path;
        LocalPathText.Inlines.Clear();
        if (string.IsNullOrEmpty(path)) return;

        var segments = path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return;

        string cumulative = segments[0] + Path.DirectorySeparatorChar;
        AddLocalPathSegment(segments[0], cumulative);

        for (int i = 1; i < segments.Length; i++)
        {
            LocalPathText.Inlines.Add(new Run(Path.DirectorySeparatorChar.ToString()));
            cumulative = Path.Combine(cumulative, segments[i]);
            AddLocalPathSegment(segments[i], cumulative);
        }
    }

    private void AddLocalPathSegment(string text, string path)
    {
        var link = new Hyperlink(new Run(text)) { Tag = path };
        link.Click += LocalPathSegment_Click;
        LocalPathText.Inlines.Add(link);
    }

    private void LocalPathSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink { Tag: string path } || !Directory.Exists(path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    // Same editable-path-bar pattern as the FTP panel's RemotePathText/RemotePathEditBox,
    // just with "add" semantics instead of "navigate" (see this Grid's own XAML comment) -
    // clicking an actual breadcrumb segment above already routed through
    // LocalPathSegment_Click and marked the event handled, so this only fires for a click
    // that fell through to blank space past the segments.
    private void LocalPathText_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        LocalPathEditBox.Text = _localDisplayedPath;
        LocalPathText.Visibility = Visibility.Collapsed;
        LocalPathEditBox.Visibility = Visibility.Visible;
        LocalPathEditBox.Focus();
        LocalPathEditBox.SelectAll();
    }

    private void ExitLocalPathEditMode()
    {
        LocalPathEditBox.Visibility = Visibility.Collapsed;
        LocalPathText.Visibility = Visibility.Visible;
    }

    // Enter adds the typed folder's top-level .jpg/.jpeg files to whatever's already
    // loaded - the exact same operation as Add Folders..., just driven by a typed path
    // instead of a folder-browser dialog result. Stays in edit mode with an inline error on
    // failure (bad path, unreadable folder, nothing matching) rather than a modal popup, so
    // a typo stays visible and easy to fix - same reasoning as the FTP side's
    // RemotePathEditBox_KeyDown.
    private async void LocalPathEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            string typed = LocalPathEditBox.Text.Trim();
            if (typed.Length == 0) { ExitLocalPathEditMode(); return; }

            LocalPathStatusText.Visibility = Visibility.Collapsed;

            if (!Directory.Exists(typed))
            {
                LocalPathStatusText.Text = $"Folder not found: \"{typed}\"";
                LocalPathStatusText.Visibility = Visibility.Visible;
                return;
            }

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(typed, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception ex)
            {
                LocalPathStatusText.Text = $"Could not read \"{typed}\": {ex.Message}";
                LocalPathStatusText.Visibility = Visibility.Visible;
                return;
            }

            if (files.Count == 0)
            {
                LocalPathStatusText.Text = $"No .jpg/.jpeg files found directly in \"{typed}\" (subfolders are not searched).";
                LocalPathStatusText.Visibility = Visibility.Visible;
                return;
            }

            await LoadFilesAsync(files);
            ExitLocalPathEditMode();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ExitLocalPathEditMode();
        }
    }

    private void LocalPathEditBox_LostFocus(object sender, RoutedEventArgs e) => ExitLocalPathEditMode();

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select JPEG files",
            Multiselect = true,
            Filter = "JPEG Images|*.jpg;*.jpeg",
        };
        if (dlg.ShowDialog(this) == true)
            await LoadFilesAsync(dlg.FileNames);
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select folder containing JPEG files",
        };

        bool? shown;
        try
        {
            shown = dlg.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the folder browser: {ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (shown != true) return;

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(dlg.FolderName, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not read folder:\n{dlg.FolderName}\n\n{ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (files.Count == 0)
        {
            MessageBox.Show(this, $"No .jpg/.jpeg files found directly in:\n{dlg.FolderName}\n\n" +
                "(Subfolders are not searched.)", "No files found", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await LoadFilesAsync(files);
    }

    // --- Find Duplicates ---
    // DuplicateFinderPanelRoot replaces MainContentPanelRoot entirely while shown (see the
    // XAML comment above DuplicateFinderPanelRoot) - this is a deliberate excursion into a
    // results view, not something toggled back and forth like the Exif/FTP tabs.

    private readonly ObservableCollection<DuplicateGroupViewModel> DuplicateGroups = new();

    // Quick Search is the fast, metadata-based scan (file size + EXIF-preferred timestamp
    // + dimensions/Make/Model/GPS corroboration - see DuplicateFinder.FindDuplicateGroups);
    // Block Search reads every byte of every file and groups by exact content hash instead
    // (DuplicateFinder.FindDuplicateGroupsByHash) - slower but definitive. Both prompt for
    // their own folder and share the same picker/progress/results-population flow below,
    // only the actual scan function differs.
    private async void QuickSearchMenuItem_Click(object sender, RoutedEventArgs e) =>
        await RunDuplicateScanAsync<FileEntry>("Select folder to scan for duplicate photos (Quick Search)",
            (dir, progress) => Task.Run(() => DuplicateFinder.FindDuplicateGroups(dir, recursive: true, progress)),
            entry => new DuplicateFileItem(entry));

    // Block Search matches by exact byte-for-byte content hash, which needs no EXIF to
    // compare - unlike Quick Search, it scans every file in the folder, not just photos.
    private async void BlockSearchMenuItem_Click(object sender, RoutedEventArgs e) =>
        await RunDuplicateScanAsync<string>("Select folder to scan for duplicate files (Block Search)",
            (dir, progress) => Task.Run(() => DuplicateFinder.FindDuplicateGroupsByHash(dir, recursive: true, progress)),
            path => new DuplicateFileItem(path));

    private async Task RunDuplicateScanAsync<T>(string dialogTitle,
        Func<string, IProgress<(int Done, int Total)>, Task<(List<List<T>> Groups, List<string> Errors)>> scan,
        Func<T, DuplicateFileItem> toItem)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = dialogTitle };

        bool? shown;
        try
        {
            shown = dlg.ShowDialog(this);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the folder browser: {ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (shown != true) return;

        AddFilesButton.IsEnabled = false;
        AddFolderButton.IsEnabled = false;
        LoadingPanel.Visibility = Visibility.Visible;
        LoadingStatusText.Text = "Scanning for duplicate files...";
        LoadingProgressBar.Value = 0;

        List<List<T>> groups;
        List<string> errors;
        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                LoadingProgressBar.Maximum = Math.Max(1, p.Total);
                LoadingProgressBar.Value = p.Done;
                LoadingStatusText.Text = $"Scanning {p.Done} of {p.Total}: looking for duplicates...";
            });
            (groups, errors) = await scan(dlg.FolderName, progress);
        }
        finally
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            AddFilesButton.IsEnabled = true;
            AddFolderButton.IsEnabled = true;
        }

        DuplicateGroups.Clear();
        foreach (var group in groups)
            DuplicateGroups.Add(new DuplicateGroupViewModel(group.Select(toItem)));

        UpdateDuplicateFinderHeader(dlg.FolderName);

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be scanned:\n" + string.Join("\n", errors),
                "Find Duplicates", MessageBoxButton.OK, MessageBoxImage.Warning);

        MainContentPanelRoot.Visibility = Visibility.Collapsed;
        DuplicateFinderPanelRoot.Visibility = Visibility.Visible;
    }

    private string _duplicateScanDirectory = "";

    private void UpdateDuplicateFinderHeader(string? scannedDirectory = null)
    {
        if (scannedDirectory != null) _duplicateScanDirectory = scannedDirectory;
        int fileCount = DuplicateGroups.Sum(g => g.Files.Count);
        DuplicateFinderHeaderText.Text = DuplicateGroups.Count == 0
            ? $"No duplicates found in {_duplicateScanDirectory}."
            : $"Found {DuplicateGroups.Count} duplicate group(s), {fileCount} file(s) total, in {_duplicateScanDirectory}.";
    }

    private void CloseDuplicateFinder_Click(object sender, RoutedEventArgs e)
    {
        DuplicateFinderPanelRoot.Visibility = Visibility.Collapsed;
        MainContentPanelRoot.Visibility = Visibility.Visible;
    }

    private void DeleteSelectedDuplicates_Click(object sender, RoutedEventArgs e)
    {
        var selected = DuplicateGroups.SelectMany(g => g.Files).Where(f => f.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "No files are selected.", "Delete Duplicates", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"Move {selected.Count} selected file(s) to the Recycle Bin?",
            "Delete Duplicates", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var errors = new List<string>();
        foreach (var item in selected)
        {
            try
            {
                // Recycle Bin, not a permanent delete - same convention as DeletePhoto_Click.
                VbFileIO.FileSystem.DeleteFile(item.FilePath, VbFileIO.UIOption.OnlyErrorDialogs, VbFileIO.RecycleOption.SendToRecycleBin);
            }
            catch (Exception ex)
            {
                errors.Add($"{item.FileName}: {ex.Message}");
                continue;
            }

            // A group that drops below 2 members is no longer a "duplicate group" to
            // review - remove it entirely rather than leaving a lone leftover row.
            foreach (var group in DuplicateGroups.ToList())
            {
                if (!group.Files.Remove(item)) continue;
                if (group.Files.Count < 2) DuplicateGroups.Remove(group);
                break;
            }
        }

        UpdateDuplicateFinderHeader();

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be deleted:\n" + string.Join("\n", errors),
                "Delete Duplicates", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void PreviewImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Image (unlike Control-derived elements such as the old ListBox) has no built-in
        // MouseDoubleClick event, so double-click is detected manually via ClickCount here.
        if (e.ClickCount != 2) return;

        // Opens whatever file is actually shown in the Preview panel right now - that's
        // _previewDisplayedEntry, not necessarily _currentEntry, since hovering a different
        // thumbnail temporarily peeks at it there (see ShowPreviewFor/Thumbnail_MouseEnter).
        if (_previewDisplayedEntry is not { } entry) return;

        try
        {
            // UseShellExecute = true hands this to Windows, which opens it with
            // whatever program is set as the default for .jpg/.jpeg - same as
            // double-clicking the file in File Explorer.
            Process.Start(new ProcessStartInfo(entry.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open {entry.FileName}: {ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeletePhoto_Click(object sender, RoutedEventArgs e)
    {
        // Deletes whichever file is actually shown in the Preview panel right now - same
        // "whatever's currently displayed" target as double-clicking it (see
        // _previewDisplayedEntry's comment above).
        if (_previewDisplayedEntry is not { } entry) return;

        var result = MessageBox.Show(this,
            $"Move \"{entry.FileName}\" to the Recycle Bin?",
            "Delete photo", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        try
        {
            // Sends to the Recycle Bin rather than a permanent delete - OnlyErrorDialogs
            // suppresses Explorer's own progress UI but still shows a real error dialog if
            // the delete fails (e.g. the file is locked), rather than failing silently.
            VbFileIO.FileSystem.DeleteFile(entry.FilePath, VbFileIO.UIOption.OnlyErrorDialogs, VbFileIO.RecycleOption.SendToRecycleBin);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not delete {entry.FileName}: {ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        Files.Remove(entry);
        SetCurrentEntry(null);
        CurrentTags.Clear();
        UpdateMap();
        ShowPreviewFor(null);
        UpdateSelectedCountText();
        ShowStatus($"Moved {entry.FileName} to the Recycle Bin.");
    }

    // --- Hover preview ---
    // Selecting a file "fixes" its image in the preview panel persistently; hovering a
    // different thumbnail temporarily peeks at it after a 1s delay, then reverts back to
    // the fixed/selected one (not to blank) once the mouse leaves.

    private const int PreviewPixelWidth = 900;
    private DispatcherTimer? _hoverTimer;

    // The unedited, orientation-corrected base bitmap at preview resolution for whichever
    // entry the Edit panel is currently wired to (_currentEntry) - reloaded whenever that
    // changes, then the Edit sliders' live pipeline (RenderEditedPreview) re-renders from
    // this base on every adjustment instead of re-decoding the file from disk each time.
    private BitmapSource? _currentPreviewBase;

    // Whichever file is actually shown in the Preview panel right now - the fixed/selected
    // one, or a different one being temporarily hover-peeked. Used by
    // PreviewImage_MouseDoubleClick so double-clicking always opens whatever's visible.
    private FileEntry? _previewDisplayedEntry;

    private void ShowPreviewFor(FileEntry? entry)
    {
        _previewDisplayedEntry = entry;

        if (entry == null)
        {
            _currentPreviewBase = null;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholderText.Visibility = Visibility.Visible;
            HistogramImage.Source = null;
            return;
        }

        if (entry == _currentEntry)
        {
            // The actual selected/edited file - run it through the live adjustment
            // pipeline (even with every slider at neutral, so Save/Revert/crop stay
            // consistent with whatever's actually displayed).
            _currentPreviewBase = entry.LoadPreview(PreviewPixelWidth);
            RenderEditedPreview();
            return;
        }

        // A different file just being hover-peeked (see Thumbnail_MouseEnter/Leave) -
        // show it plain/unedited; it reverts back to _currentEntry's edited preview via
        // ShowPreviewFor(_currentEntry) as soon as the hover ends.
        PreviewImage.Source = entry.LoadPreview(PreviewPixelWidth);
        PreviewImage.Visibility = Visibility.Visible;
        PreviewPlaceholderText.Visibility = Visibility.Collapsed;
    }

    private void RenderEditedPreview()
    {
        if (_currentEntry == null || _currentPreviewBase == null)
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholderText.Visibility = Visibility.Visible;
            HistogramImage.Source = null;
            return;
        }

        float[] grainNoise = _currentEntry.GetOrCreatePreviewGrainNoise(
            _currentPreviewBase.PixelWidth * _currentPreviewBase.PixelHeight);
        WriteableBitmap adjusted = PhotoAdjustments.Apply(_currentPreviewBase, _currentEntry.Edit, grainNoise);

        PreviewImage.Source = adjusted;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewPlaceholderText.Visibility = Visibility.Collapsed;

        RenderHistogram(adjusted);
    }

    private void RenderHistogram(BitmapSource adjusted)
    {
        var (rHist, gHist, bHist) = PhotoAdjustments.ComputeRgbHistograms(adjusted);
        int max = Math.Max(1, Math.Max(rHist.Max(), Math.Max(gHist.Max(), bHist.Max())));

        const int w = 256, h = 80;
        const byte bg = 24, bright = 235;
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = bg; pixels[i + 1] = bg; pixels[i + 2] = bg; pixels[i + 3] = 255;
        }

        // Square-root scale, not linear - a photo's histogram is usually dominated by one
        // or two tall spikes that would otherwise flatten every other bucket down to an
        // invisible sliver.
        int BarHeight(int[] hist, int x) => (int)(Math.Sqrt((double)hist[x] / max) * (h - 1));

        for (int x = 0; x < w; x++)
        {
            int rh = BarHeight(rHist, x);
            int gh = BarHeight(gHist, x);
            int bh = BarHeight(bHist, x);
            int colHeight = Math.Max(rh, Math.Max(gh, bh));

            for (int y = 0; y < colHeight; y++)
            {
                int py = h - 1 - y;
                int idx = (py * w + x) * 4;
                // Each channel contributes its own color wherever its own bar reaches
                // this height - overlapping channels combine (e.g. R+G = yellow, all
                // three = white/gray), the same convention Lightroom/Photoshop use.
                pixels[idx] = y < bh ? bright : bg;         // B (BGRA order)
                pixels[idx + 1] = y < gh ? bright : bg;     // G
                pixels[idx + 2] = y < rh ? bright : bg;     // R
                pixels[idx + 3] = 255;
            }
        }

        var bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        bmp.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        bmp.Freeze();
        HistogramImage.Source = bmp;
    }

    private void SaveEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEntry == null) return;
        if (!_currentEntry.Edit.HasAnyEdit)
        {
            ShowStatus("No edits to save.");
            return;
        }

        string? error = _currentEntry.SaveEdit();
        if (error != null)
        {
            MessageBox.Show(this, error, "Save edit failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // The file's actual pixels changed, so the cached preview base needs reloading
        // too, not just the (already-reset-by-SaveEdit) slider values.
        _currentPreviewBase = _currentEntry.LoadPreview(PreviewPixelWidth);
        RenderEditedPreview();
        ShowStatus($"Saved edits to {_currentEntry.FileName}.");
    }

    private void RevertEdit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEntry == null) return;
        _currentEntry.Edit.Reset();
        ShowStatus("Reverted edits.");
    }

    // The slider value TextBoxes default to committing on LostFocus (TextBox.Text's
    // normal default) rather than PropertyChanged, specifically so the live-reformatting
    // (e.g. "1.5" becoming "1.50") doesn't fight the user while they're still typing -
    // this just makes Enter commit immediately too, same pattern as the filename editor.
    private void SliderValueBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox tb) return;
        e.Handled = true;
        tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        Keyboard.ClearFocus();
    }

    private void Thumbnail_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileEntry entry }) return;

        _hoverTimer?.Stop();
        _hoverTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer!.Stop();
            ShowPreviewFor(entry);
        };
        _hoverTimer.Start();
    }

    private void Thumbnail_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverTimer?.Stop();
        ShowPreviewFor(_currentEntry);
    }

    // A plain mouse click into a TextBox that doesn't have focus yet does two things in
    // WPF: it focuses the control (firing GotFocus, where SelectAll below runs), and then,
    // as part of the SAME click, places a bare caret at the clicked character position -
    // which runs AFTER GotFocus and silently undoes the SelectAll. The net effect: clicking
    // into a different row's filename to switch to it, then immediately typing, inserts the
    // new characters into the MIDDLE of that row's existing name instead of replacing it
    // (exactly the "renaming the wrong file" / "text inserted where I click" bug report).
    // Standard WPF fix: intercept the click before the TextBox's own default handling runs,
    // focus+select-all ourselves, and mark it handled so the default caret placement never
    // happens.
    private void FileNameEditor_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox tb || tb.IsKeyboardFocusWithin) return;
        e.Handled = true;
        tb.Focus();
        tb.SelectAll();
    }

    private void FileNameEditor_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb) tb.SelectAll();
    }

    private void FileNameEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not FileEntry entry) return;
        CommitRename(entry, tb);
    }

    private void FileNameEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not FileEntry entry) return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitRename(entry, tb);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            tb.Text = entry.FileName;
            Keyboard.ClearFocus();
        }
    }

    private void CommitRename(FileEntry entry, TextBox tb)
    {
        string newName = tb.Text;
        if (newName == entry.FileName) return;

        string? error = entry.Rename(newName);
        if (error != null)
        {
            MessageBox.Show(this, error, "Rename failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            tb.Text = entry.FileName;
            return;
        }

        ShowStatus($"Renamed to {entry.FileName}.");
    }

    // --- Drag files out to another app (Explorer, email, etc.) ---

    private Point _dragStartPoint;
    private bool _dragArmed;
    private FileEntry? _deferredSelectionEntry;

    private void FileListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _deferredSelectionEntry = null;
        // Only arm a drag if the click actually landed on a row - not on the editable
        // filename TextBox (that click is for placing a caret/selecting text to rename),
        // and not on the ListBox's own scrollbar or any other chrome outside the rows.
        // Missing the second check used to mean dragging the scrollbar thumb got
        // reinterpreted as a file drag-out the moment it crossed the drag threshold
        // below, since PreviewMouseMove had no way to tell a scrollbar drag from a row
        // drag - DragDrop.DoDragDrop would hijack the gesture and the thumb simply
        // wouldn't move.
        _dragArmed = FindAncestor<TextBox>(e.OriginalSource as DependencyObject) == null &&
            FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) != null;
        if (!_dragArmed) return;

        // WPF's default behavior collapses the selection down to just the clicked item
        // immediately on mouse-down, even if it was already part of a larger selection -
        // which meant dragging always only ever picked up one file, no matter how many
        // were selected beforehand. Windows Explorer avoids this by deferring that
        // collapse until mouse-up, so a drag starting from an already-selected item can
        // still pick up the whole selection. Only intervene for a plain click (no Ctrl/
        // Shift) on an item that's already selected - anything else should behave as
        // WPF normally would (click a new item to select just it, Ctrl/Shift to toggle
        // or range-select).
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item != null && item.IsSelected && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _deferredSelectionEntry = item.DataContext as FileEntry;
        }
    }

    private void FileListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Only runs if PreviewMouseLeftButtonDown deferred a selection-collapse above and
        // no drag ended up starting (PreviewMouseMove clears this once a drag begins) -
        // i.e. this was just a plain click on an already-selected item, so now apply the
        // click's normal effect (select just this one).
        if (_deferredSelectionEntry != null)
        {
            FileListBox.SelectedItem = _deferredSelectionEntry;
            _deferredSelectionEntry = null;
        }
    }

    private void FileListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        if (FileListBox.SelectedItems.Count == 0) return;

        Point current = e.GetPosition(null);
        if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _dragArmed = false;
        _deferredSelectionEntry = null;

        string[] paths = FileListBox.SelectedItems.Cast<FileEntry>().Select(f => f.FilePath).ToArray();
        if (paths.Length == 0) return;

        var data = new DataObject(DataFormats.FileDrop, paths);
        DragDrop.DoDragDrop(FileListBox, data, DragDropEffects.Copy);
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source != null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void FileListBox_DragEnter(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileListBox_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var dropped = (string[])e.Data.GetData(DataFormats.FileDrop);

        bool IsJpeg(string p) => p.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                  p.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);

        var files = new List<string>();
        foreach (var path in dropped)
        {
            if (Directory.Exists(path))
                files.AddRange(Directory.EnumerateFiles(path, "*.*", SearchOption.TopDirectoryOnly).Where(IsJpeg));
            else if (IsJpeg(path))
                files.Add(path);
        }

        if (files.Count == 0)
        {
            MessageBox.Show(this, "No .jpg/.jpeg files found in what was dropped.\n\n(Subfolders are not searched.)",
                "Nothing to load", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await LoadFilesAsync(files);
    }

    private async Task LoadFilesAsync(IEnumerable<string> paths)
    {
        var pathList = paths.ToList();
        if (pathList.Count == 0) return;

        AddFilesButton.IsEnabled = false;
        AddFolderButton.IsEnabled = false;
        LoadingPanel.Visibility = Visibility.Visible;
        LoadingProgressBar.Maximum = pathList.Count;
        LoadingProgressBar.Value = 0;

        // Same file (by full path) already in the list shouldn't be loaded again -
        // checked up front and kept current as files are added, rather than letting
        // duplicates slip in (e.g. dragging the same folder in twice).
        var loadedPaths = new HashSet<string>(Files.Select(f => f.FilePath), StringComparer.OrdinalIgnoreCase);

        var errors = new List<string>();
        int completed = 0;
        int skipped = 0;

        try
        {
            foreach (var path in pathList)
            {
                LoadingStatusText.Text = $"Loading {completed + 1} of {pathList.Count}: {Path.GetFileName(path)}";

                if (!loadedPaths.Add(path))
                {
                    skipped++;
                    completed++;
                    LoadingProgressBar.Value = completed;
                    continue;
                }

                try
                {
                    // Parsing EXIF and decoding/resizing the thumbnail are the slow parts -
                    // run each off the UI thread so the window stays responsive and the
                    // progress bar can actually repaint between files.
                    var entry = await Task.Run(() => new FileEntry(path));
                    Files.Add(entry);
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }

                completed++;
                LoadingProgressBar.Value = completed;
            }
        }
        finally
        {
            LoadingPanel.Visibility = Visibility.Collapsed;
            AddFilesButton.IsEnabled = true;
            AddFolderButton.IsEnabled = true;
        }

        if (skipped > 0)
            ShowStatus($"Skipped {skipped} file(s) already loaded.");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be loaded:\n" + string.Join("\n", errors),
                "Load errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RemoveFiles_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in FileListBox.SelectedItems.Cast<FileEntry>().ToList())
            Files.Remove(item);

        SetCurrentEntry(null);
        CurrentTags.Clear();
        UpdateMap();
        ShowPreviewFor(null);
        UpdateSelectedCountText();
    }

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => RotateSelected(RotationKind.Left90);
    private void RotateRight_Click(object sender, RoutedEventArgs e) => RotateSelected(RotationKind.Right90);
    private void Rotate180_Click(object sender, RoutedEventArgs e) => RotateSelected(RotationKind.Flip180);

    private void RotateSelected(RotationKind kind)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Select a file first.", "No file selected");
            return;
        }

        var errors = new List<string>();
        int applied = 0;
        foreach (var entry in targets)
        {
            string? error = entry.Rotate(kind);
            if (error != null)
                errors.Add($"{entry.FileName}: {error}");
            else
                applied++;
        }

        // The currently-displayed preview/histogram was rendered from a cached base
        // bitmap decoded with the OLD orientation - reload it so it reflects the rotation.
        if (_currentEntry != null && targets.Contains(_currentEntry))
        {
            _currentPreviewBase = _currentEntry.LoadPreview(PreviewPixelWidth);
            RenderEditedPreview();
        }

        ShowStatus(targets.Count > 1
            ? $"Rotated {applied} of {targets.Count} file(s)."
            : applied > 0 ? "Rotated." : "");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be rotated:\n" + string.Join("\n", errors),
                "Rotate errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void BulkRename_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Select the files to rename first.", "No files selected");
            return;
        }
        if (targets.Count > 999)
        {
            MessageBox.Show(this,
                $"Can only bulk rename up to 999 files at a time (you selected {targets.Count}).",
                "Too many files", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new BulkRenameWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        string baseName = dlg.ResultBaseName;
        int startNumber = dlg.ResultStartNumber;

        var ordered = targets.OrderBy(GetCaptureDate).ToList();

        var errors = new List<string>();
        int renamed = 0;

        for (int i = 0; i < ordered.Count; i++)
        {
            var entry = ordered[i];
            string newName = $"{baseName}-{startNumber + i:D3}{Path.GetExtension(entry.FileName)}";

            string? error = entry.Rename(newName);
            if (error != null)
                errors.Add($"{entry.FileName}: {error}");
            else
                renamed++;
        }

        ShowStatus($"Bulk renamed {renamed} of {ordered.Count} file(s).");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be renamed:\n" + string.Join("\n", errors),
                "Bulk rename errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void FindReplace_Click(object sender, RoutedEventArgs e)
    {
        if (Files.Count == 0)
        {
            MessageBox.Show(this, "Add some files first.", "No files loaded");
            return;
        }

        var dlg = new FindReplaceWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var comparison = dlg.ResultMatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var errors = new List<string>();
        int renamed = 0;

        // Applies to every loaded file, not just the selection - files whose name doesn't
        // contain the search text are simply left alone, so there's no need to pre-select
        // just the ones you want changed.
        foreach (var entry in Files.ToList())
        {
            string baseName = Path.GetFileNameWithoutExtension(entry.FileName);
            if (baseName.IndexOf(dlg.ResultFind, comparison) < 0) continue;

            string newName = baseName.Replace(dlg.ResultFind, dlg.ResultReplace, comparison)
                + Path.GetExtension(entry.FileName);

            string? error = entry.Rename(newName);
            if (error != null)
                errors.Add($"{entry.FileName}: {error}");
            else
                renamed++;
        }

        ShowStatus($"Find and replace: renamed {renamed} file(s).");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be renamed:\n" + string.Join("\n", errors),
                "Find and replace errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void LowercaseExtensions_Click(object sender, RoutedEventArgs e)
    {
        if (Files.Count == 0)
        {
            MessageBox.Show(this, "Add some files first.", "No files loaded");
            return;
        }

        var errors = new List<string>();
        int renamed = 0;

        // Applies to every loaded file, same as Find and Replace - files whose extension
        // is already lowercase are simply left alone, so there's no need to pre-select
        // just the ones that need fixing.
        foreach (var entry in Files.ToList())
        {
            string ext = Path.GetExtension(entry.FileName);
            string lowerExt = ext.ToLowerInvariant();
            if (ext == lowerExt) continue;

            string newName = Path.GetFileNameWithoutExtension(entry.FileName) + lowerExt;
            string? error = entry.Rename(newName);
            if (error != null)
                errors.Add($"{entry.FileName}: {error}");
            else
                renamed++;
        }

        ShowStatus($"Lowercase extensions: renamed {renamed} file(s).");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files could not be renamed:\n" + string.Join("\n", errors),
                "Lowercase extensions errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        FileListBox.SelectAll();
    }

    // Used by the "Only fill empty fields" checkbox (CommitRowEdit) to decide whether a
    // given selected file should be skipped rather than overwritten.
    private static bool EntryHasValue(FileEntry entry, ExifTag tag)
    {
        if (!entry.Image.Properties.Contains(tag)) return false;
        string text = entry.Image.Properties.Get(tag).ToString() ?? "";
        return !string.IsNullOrWhiteSpace(text);
    }

    // --- Undo (Ctrl+Z) ---
    // Covers every EXIF tag write in the app: inline grid edits, Add Tag, Remove Tag, Fix
    // Software Field, and map-click location sets. Deliberately does NOT cover renames,
    // rotations, or the photo-editing panel - those are separate, already-reversible-by-
    // other-means operations (Revert button, re-rename, re-rotate) and adding them here
    // would mean snapshotting file paths/pixels too, a much bigger feature than "undo my
    // last tag edit."

    private readonly record struct TagSnapshot(ExifTag Tag, ExifProperty? Prior);

    private sealed class UndoAction
    {
        public required string Description;
        public required List<(FileEntry Entry, List<TagSnapshot> Snapshots)> Entries;
    }

    private readonly List<UndoAction> _undoStack = new();
    private const int MaxUndoDepth = 50;

    // Captures a tag's current value (or "didn't exist") BEFORE it gets overwritten, so
    // Undo can put it back exactly - including removing the tag again if it didn't exist
    // before this edit added it.
    private static TagSnapshot CaptureTag(FileEntry entry, ExifTag tag) =>
        new(tag, entry.Image.Properties.Contains(tag) ? entry.Image.Properties.Get(tag) : null);

    private void PushUndo(string description, List<(FileEntry Entry, List<TagSnapshot> Snapshots)> entries)
    {
        if (entries.Count == 0) return;
        _undoStack.Add(new UndoAction { Description = description, Entries = entries });
        if (_undoStack.Count > MaxUndoDepth) _undoStack.RemoveAt(0);
    }

    private void UndoLastChange()
    {
        if (_undoStack.Count == 0)
        {
            ShowStatus("Nothing to undo.");
            return;
        }

        var action = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);

        var errors = new List<string>();
        foreach (var (entry, snapshots) in action.Entries)
        {
            try
            {
                foreach (var snap in snapshots)
                {
                    if (snap.Prior == null)
                        entry.Image.Properties.Remove(snap.Tag);
                    else
                        entry.Image.Properties.Set(snap.Prior);
                }
                entry.IsDirty = true;

                SaveWithRetry(entry);
                entry.IsDirty = false;
                entry.RefreshGpsStatus();
                entry.RefreshFileMetadata();
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        RefreshCurrentTags();
        UpdateMap();
        ShowStatus($"Undid: {action.Description}.");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems while undoing:\n" + string.Join("\n", errors),
                "Undo errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // Ctrl+Z here undoes the last EXIF tag change (see UndoLastChange above) - but a
    // TextBox has its own built-in Ctrl+Z for in-progress typed text, which should take
    // priority while there's actually something for it to undo, so a typo fix doesn't
    // accidentally yank back an already-saved change instead.
    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            if (_remoteClient == null) return;
            e.Handled = true;
            await RequestRemoteRefreshAsync();
            return;
        }

        if (e.Key != Key.Z || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (ShouldDeferToTextBoxUndo()) return;

        e.Handled = true;
        UndoLastChange();
    }

    private static bool ShouldDeferToTextBoxUndo() => Keyboard.FocusedElement is TextBox { CanUndo: true };

    // DateTimeOriginal (when the photo was actually taken) if present; falls back to the
    // file's own last-write time for files with no such EXIF tag.
    private static DateTime GetCaptureDate(FileEntry entry)
    {
        try
        {
            if (entry.Image.Properties.Contains(ExifTag.DateTimeOriginal))
            {
                object? value = entry.Image.Properties.Get(ExifTag.DateTimeOriginal).Value;
                if (value is DateTime dt) return dt;
                if (DateTime.TryParse(value?.ToString(), out var parsed)) return parsed;
            }
        }
        catch
        {
            // fall through to file time below
        }
        return File.GetLastWriteTime(entry.FilePath);
    }

    // --- Save ---

    private void SaveChanges_Click(object sender, RoutedEventArgs e)
    {
        var dirty = Files.Where(f => f.IsDirty).ToList();

        // Editing with multiple files selected already auto-saves as you go, so by the
        // time this button is clicked there's often genuinely nothing left dirty - say so
        // explicitly rather than leaving a "Saved 0 file(s)" status line that looks the
        // same whether nothing needed saving or something went silently wrong.
        if (dirty.Count == 0)
        {
            MessageBox.Show(this, "No unsaved changes - everything is already saved.",
                "Save Changes", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveEntries(dirty);
    }

    private void SaveEntries(IEnumerable<FileEntry> entries)
    {
        var saved = new List<FileEntry>();
        var errors = new List<string>();
        var list = entries.ToList();
        foreach (var entry in list)
        {
            try
            {
                SaveWithRetry(entry);
                entry.IsDirty = false;
                saved.Add(entry);
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        ShowStatus($"Saved {saved.Count} file(s).");

        if (saved.Count == 1)
            MessageBox.Show(this, $"{saved[0].FileName} has been updated!",
                "Save Changes", MessageBoxButton.OK, MessageBoxImage.Information);
        else if (saved.Count > 1)
            MessageBox.Show(this, "All files have been updated!",
                "Save Changes", MessageBoxButton.OK, MessageBoxImage.Information);

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files failed to save:\n" + string.Join("\n", errors),
                "Save errors", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    // --- Per-file raw tag grid ---

    private void FileListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The grid displays the first selected file (in list order) as an editable
        // template. If more than one file is selected, edits made in the grid are applied
        // (and saved) to every selected file, not just this one.
        SetCurrentEntry(SelectedEntries.FirstOrDefault());
        RefreshCurrentTags();
        UpdateMap();
        ShowPreviewFor(_currentEntry);
        UpdateSelectedCountText();
        UpdateUploadArrowState();
    }

    private void UpdateSelectedCountText()
    {
        int count = FileListBox.SelectedItems.Count;
        SelectedCountText.Text = count switch
        {
            0 => "",
            1 => "1 selected",
            _ => $"{count} selected",
        };
    }

    // Attribution tags shown first, always present as a real value or a blank editable
    // placeholder - so bulk-filling Artist/Copyright across several selected files is as
    // easy as typing into the row (same mechanism as the GPS fields below).
    private static readonly (ExifTag Tag, IFD Ifd, string Name, string TypeName, string Example)[] AttributionTags =
    {
        (ExifTag.Artist, IFD.Zeroth, "Artist", "ExifAscii", "Jane Doe"),
        (ExifTag.Copyright, IFD.Zeroth, "Copyright", "ExifAscii", "© 2026 Jane Doe"),
    };

    // The four GPS position tags shown as editable rows, always in this fixed order,
    // using the real saved value if present or a blank editable placeholder if not.
    // Also doubles as the name-override table below. GPSLatitudeRef/GPSLongitudeRef are
    // deliberately not listed here - they're derived automatically from the sign of the
    // decimal degree value typed into GPSLatitude/GPSLongitude (see
    // PropertyBuilder.BuildGpsCoordinate) rather than edited directly.
    private static readonly (ExifTag Tag, IFD Ifd, string Name, string TypeName, string Example)[] GpsPositionTags =
    {
        (ExifTag.GPSLatitude, IFD.GPS, "GPSLatitude", "ExifURationalArray", "44.518597"),
        (ExifTag.GPSLongitude, IFD.GPS, "GPSLongitude", "ExifURationalArray", "-111.4981226"),
        (ExifTag.GPSAltitude, IFD.GPS, "GPSAltitude", "ExifURational", "120.5"),
        (ExifTag.GPSAltitudeRef, IFD.GPS, "GPSAltitudeRef", "ExifByte", ""),
    };

    // Written automatically alongside GPSLatitude/GPSLongitude - never shown as their own
    // row, so they must be skipped explicitly in the "everything else" loop below too
    // (not just left out of GpsPositionTags, which only controls the pinned/placeholder rows).
    private static readonly HashSet<ExifTag> AutoManagedGpsRefTags = new()
    {
        ExifTag.GPSLatitudeRef, ExifTag.GPSLongitudeRef,
    };

    private static readonly HashSet<ExifTag> PinnedTagSet =
        AttributionTags.Select(p => p.Tag).Concat(GpsPositionTags.Select(p => p.Tag)).ToHashSet();

    private void RefreshCurrentTags()
    {
        CurrentTags.Clear();
        if (_currentEntry == null) return;

        // Attribution tags first, always shown (real value or blank placeholder).
        foreach (var attr in AttributionTags)
            CurrentTags.Add(GetOrPlaceholderRow(attr));

        // Everything except the pinned attribution/GPS tags above, in the file's natural
        // order. "Unknown"-named tags are unrecognized/manufacturer-specific entries
        // (often MakerNote sub-tags) with no useful friendly meaning - skip them to declutter.
        foreach (var prop in _currentEntry.Image.Properties)
        {
            if (PinnedTagSet.Contains(prop.Tag)) continue;
            if (AutoManagedGpsRefTags.Contains(prop.Tag)) continue;
            if (prop.Name == "Unknown") continue;
            CurrentTags.Add(ToRow(prop, prop.Name, _currentEntry.Image.Properties));
        }

        // The GPS position tags, always in the same fixed order, at the end.
        foreach (var gps in GpsPositionTags)
            CurrentTags.Add(GetOrPlaceholderRow(gps));
    }

    // The library's own friendly-name lookup reports "Unknown" for some pinned tags once
    // they're real saved values (observed with GPSLatitudeRef/GPSLongitudeRef) - use our
    // own name instead of prop.Name so that doesn't hide them.
    private TagRow GetOrPlaceholderRow((ExifTag Tag, IFD Ifd, string Name, string TypeName, string Example) def)
    {
        if (_currentEntry!.Image.Properties.Contains(def.Tag))
        {
            var prop = _currentEntry.Image.Properties.Get(def.Tag);
            return ToRow(prop, def.Name, _currentEntry.Image.Properties);
        }

        return new TagRow
        {
            Tag = def.Tag,
            Ifd = def.Ifd,
            Name = def.Name,
            TypeName = def.TypeName,
            ValueText = string.Empty,
            OriginalValueText = string.Empty,
            EditorKind = TagRow.GetEditorKind(def.Tag),
            Example = def.Example,
        };
    }

    private static TagRow ToRow(ExifProperty prop, string name, ExifPropertyCollection<ExifProperty> properties)
    {
        string typeName = prop.GetType().Name;
        var editorKind = TagRow.GetEditorKind(prop.Tag);
        string valueText;

        if (prop.Tag == ExifTag.GPSLatitude || prop.Tag == ExifTag.GPSLongitude)
        {
            // Shown/edited as a single signed decimal degree value - the sign alone
            // determines the (no-longer-manually-edited) Ref tag's N/S or E/W.
            valueText = FormatGpsDecimal(prop, properties);
        }
        else if (editorKind != TagEditorKind.Text)
        {
            // Ref/dropdown field (GPSAltitudeRef): once saved, the library re-parses this
            // as an ExifEnumProperty<T> wrapper with a friendly name like "AboveSeaLevel" -
            // a type PropertyBuilder can't reconstruct, which broke editing a field a
            // second time. Always write it back using our own known-good type instead of
            // trusting prop.GetType(), and normalize the display text to the raw code the
            // dropdown's items use.
            typeName = GpsPositionTags.First(g => g.Tag == prop.Tag).TypeName;
            valueText = NormalizeRefValue(prop.Tag, prop.ToString() ?? string.Empty);
        }
        else
        {
            valueText = FormatValueText(prop, typeName);
        }

        return new TagRow
        {
            Tag = prop.Tag,
            Ifd = prop.IFD,
            Name = name,
            TypeName = typeName,
            EditorKind = editorKind,
            ValueText = valueText,
            OriginalValueText = valueText,
        };
    }

    private static string NormalizeRefValue(ExifTag tag, string raw) => (tag, raw) switch
    {
        (ExifTag.GPSLatitudeRef, "North") => "N",
        (ExifTag.GPSLatitudeRef, "South") => "S",
        (ExifTag.GPSLongitudeRef, "East") => "E",
        (ExifTag.GPSLongitudeRef, "West") => "W",
        (ExifTag.GPSAltitudeRef, "AboveSeaLevel") => "0",
        (ExifTag.GPSAltitudeRef, "BelowSeaLevel") => "1",
        _ => raw, // already a raw code (e.g. freshly-set "N") or unrecognized - pass through
    };

    // GPS coordinates are stored as a 3-value rational array; the library's own ToString()
    // for that raw type looks like "[44/1 66/1 641/7]", which isn't how people read
    // coordinates. Re-render it as "44° 6' 40.1\"" - still round-trips through
    // PropertyBuilder.ParseThreeNumbers if edited.
    private static string FormatValueText(ExifProperty prop, string typeName)
    {
        string raw = prop.ToString() ?? string.Empty;

        if (typeName == "ExifURationalArray" || typeName == "GPSLatitudeLongitude")
        {
            try
            {
                var dms = PropertyBuilder.ParseThreeNumbers(raw);
                return $"{dms[0]:0.###}° {dms[1]:0.###}' {dms[2]:0.###}\"";
            }
            catch
            {
                return raw;
            }
        }

        // Single rational-valued tags (e.g. GPSAltitude, FNumber, ExposureTime, FocalLength)
        // print as a raw "numerator/denominator" fraction by default (e.g. "110051/50"),
        // which reads as a huge, meaningless number. Show the computed decimal instead -
        // still round-trips through PropertyBuilder.ParseFraction if edited.
        if (typeName == "ExifURational" || typeName == "ExifSRational")
        {
            try
            {
                var (n, d) = PropertyBuilder.ParseFraction(raw);
                if (d == 0) return raw;
                return ((double)n / d).ToString("0.####", CultureInfo.InvariantCulture);
            }
            catch
            {
                return raw;
            }
        }

        return raw;
    }

    // Renders GPSLatitude/GPSLongitude as a single signed decimal degree value (e.g.
    // -111.498123) rather than the raw degrees/minutes/seconds triple - the sign comes
    // from the sibling Ref tag (N/S or E/W), read here rather than ever shown as its own
    // row. Still round-trips through PropertyBuilder.BuildGpsCoordinate if edited.
    private static string FormatGpsDecimal(ExifProperty prop, ExifPropertyCollection<ExifProperty> properties)
    {
        try
        {
            double decDeg = PropertyBuilder.ToDecimalDegrees(prop);

            ExifTag refTag = prop.Tag == ExifTag.GPSLatitude ? ExifTag.GPSLatitudeRef : ExifTag.GPSLongitudeRef;
            if (properties.Contains(refTag))
            {
                string refCode = NormalizeRefValue(refTag, properties.Get(refTag).ToString() ?? string.Empty);
                if (refCode == "S" || refCode == "W") decDeg = -decDeg;
            }

            return decDeg.ToString("0.######", CultureInfo.InvariantCulture);
        }
        catch
        {
            return prop.ToString() ?? string.Empty;
        }
    }

    // The Value column's TextBox/ComboBox editors are always live (see MainWindow.xaml) -
    // there's no separate DataGrid "edit mode" to juggle. A text field commits when it
    // loses focus; a dropdown commits as soon as a selection is made.
    // Temporary diagnostics: timestamp when a field gains focus, per-row, so LostFocus
    // can report how long it actually had focus. If it fires within ~100ms of GotFocus,
    // that's proof it was triggered by something other than the user clicking/tabbing
    // away (no one reacts that fast) - most likely WPF recycling the cell's container
    // mid-edit. Shown directly in the error dialog if the commit fails.
    private readonly Dictionary<TagRow, DateTime> _editorFocusedAt = new();

    private void ValueEditor_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagRow row })
            _editorFocusedAt[row] = DateTime.Now;
    }

    private void ValueEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TagRow row }) return;

        string newFocusTarget = Keyboard.FocusedElement?.GetType().Name ?? "(none)";
        string elapsed = _editorFocusedAt.TryGetValue(row, out var focusedAt)
            ? $"{(DateTime.Now - focusedAt).TotalMilliseconds:F0}ms since focused"
            : "no GotFocus recorded";
        CommitRowEdit(row, $"LostFocus -> {newFocusTarget} ({elapsed})");
    }

    private void RefComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 0) return;
        if (sender is not FrameworkElement { DataContext: TagRow row } editor) return;

        // All three ref dropdowns show the same row's ValueText (see MainWindow.xaml), so
        // a character typed into the text box that happens to match one of a *different*,
        // currently-invisible dropdown's item Tag (e.g. a stray "1" matching AltRefEditor's
        // "Below Sea Level") silently reselects it there too and fires this same event -
        // even though it's hidden and the user never touched it. Only treat this as a real
        // selection if it came from the dropdown actually shown for this row's EditorKind.
        if (editor.Tag is not string editorTag || editorTag != row.EditorKind.ToString()) return;

        // SelectedValue binds OneWay now (display only) - write the pick back to the row
        // explicitly here instead of relying on a TwoWay binding's reverse direction. With
        // all three dropdowns TwoWay-bound to the same ValueText, a dropdown whose items
        // didn't match the *other* field's value (e.g. AltRefEditor's "0"/"1" against a
        // typed "120.5") would fail to resolve and push that failure back, silently
        // clearing ValueText - which was quietly discarding GPSAltitude's typed value
        // with no error, since the commit saw a blank value and just skipped it.
        if (sender is ComboBox { SelectedValue: string selected })
            row.ValueText = selected;

        CommitRowEdit(row, "ComboBox SelectionChanged");
    }

    // Saving can transiently fail with a sharing violation if something else briefly
    // has the file open right after a write (antivirus real-time scanning, cloud sync,
    // Windows Search indexing - all common on files outside the local disk). Retry a
    // few times with short pauses before giving up, rather than failing on the first hit.
    private static void SaveWithRetry(FileEntry entry)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                entry.Image.Save(entry.FilePath);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                System.Threading.Thread.Sleep(150 * attempt);
            }
        }
    }

    private void CommitRowEdit(TagRow row, string triggeredBy = "")
    {
        string newText = row.ValueText;

        // Nothing actually changed (e.g. the box merely gained and lost focus) - skip
        // the parse/save work entirely rather than re-saving an unchanged value.
        if (newText == row.OriginalValueText) return;

        // A blank placeholder row (e.g. an unfilled GPS field) clicked into and left empty
        // shouldn't nag with a parse error - just leave it blank.
        if (string.IsNullOrWhiteSpace(newText)) return;

        var targets = SelectedEntries;
        if (targets.Count == 0) return;
        bool multi = targets.Count > 1;

        // Tracked separately so the error dialog says the right thing - a save failure
        // (e.g. a transient file lock) was previously mislabeled as "Could not parse
        // value" just because both stages shared one error list.
        var parseErrors = new List<string>();
        var saveErrors = new List<string>();
        int applied = 0;

        bool onlyFillEmpty = OnlyFillEmptyCheckBox.IsChecked == true;
        int skipped = 0;
        var undoEntries = new List<(FileEntry Entry, List<TagSnapshot> Snapshots)>();

        foreach (var entry in targets)
        {
            if (onlyFillEmpty && EntryHasValue(entry, row.Tag))
            {
                skipped++;
                continue;
            }

            ExifProperty newProp;
            ExifProperty? refProp = null;
            try
            {
                // Build a fresh property instance per file rather than sharing one object
                // across unrelated ImageFile.Properties collections.
                if (row.Tag == ExifTag.GPSLatitude || row.Tag == ExifTag.GPSLongitude)
                    (newProp, refProp) = PropertyBuilder.BuildGpsCoordinate(row.Tag, newText);
                else
                    newProp = PropertyBuilder.Build(row.Tag, row.TypeName, newText);
            }
            catch (Exception ex)
            {
                parseErrors.Add($"{entry.FileName}: {ex.Message}");
                continue;
            }

            try
            {
                var snapshots = new List<TagSnapshot> { CaptureTag(entry, row.Tag) };
                if (refProp != null) snapshots.Add(CaptureTag(entry, refProp.Tag));

                entry.Image.Properties.Set(newProp);
                if (refProp != null) entry.Image.Properties.Set(refProp);
                entry.IsDirty = true;

                // Always save immediately on commit, whether editing one file or many -
                // previously only multi-file edits auto-saved, which meant a single-file
                // edit just sat as an unsaved "*" until a separate Save Changes click.
                // That inconsistency repeatedly looked like "this field isn't saving".
                SaveWithRetry(entry);
                entry.IsDirty = false;
                entry.RefreshGpsStatus();
                entry.RefreshFileMetadata();

                applied++;
                undoEntries.Add((entry, snapshots));
            }
            catch (Exception ex)
            {
                saveErrors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        PushUndo($"{row.Name} edit", undoEntries);

        if (applied == 0)
        {
            // All targets were deliberately skipped (already had a value, and "only fill
            // empty" is on) rather than having actually failed - that's not an error.
            if (skipped > 0 && parseErrors.Count == 0 && saveErrors.Count == 0)
            {
                ShowStatus($"{row.Name}: all {skipped} selected file(s) already had a value - none changed.");
                return;
            }

            // Leave the typed text in place rather than rebuilding the grid (which tears
            // down and regenerates every row's controls) - the user can just fix it and
            // the field will lose focus again to retry.
            string diag = string.IsNullOrEmpty(triggeredBy) ? "" : $"\n\n[debug: triggered by {triggeredBy}, typed text was '{newText}']";
            string message = parseErrors.Count > 0
                ? $"Could not parse value: {parseErrors.FirstOrDefault()}"
                : $"Could not save: {saveErrors.FirstOrDefault()}";
            MessageBox.Show(this, $"{message}{diag}", parseErrors.Count > 0 ? "Invalid value" : "Save failed",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var errors = parseErrors.Concat(saveErrors).ToList();

        // Re-format the display value (e.g. normalizing GPS "D M S" input) for single-file
        // edits; multi-file edits get a fresh row from the next RefreshCurrentTags instead.
        if (!multi)
        {
            row.ValueText = newText;
            row.OriginalValueText = newText;
        }

        ShowStatus(multi
            ? $"{row.Name} saved to {applied} of {targets.Count} file(s)."
                + (skipped > 0 ? $" ({skipped} already had a value, skipped)" : "")
            : $"{row.Name} saved.");

        if (row.Tag == ExifTag.GPSLatitude || row.Tag == ExifTag.GPSLongitude)
            UpdateMap();

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems:\n" + string.Join("\n", errors),
                "Apply errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Select a file first.", "No file selected");
            return;
        }

        var dlg = new AddTagWindow { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result == null) return;

        bool multi = targets.Count > 1;
        bool onlyFillEmpty = OnlyFillEmptyCheckBox.IsChecked == true;
        var errors = new List<string>();
        int applied = 0;
        int skipped = 0;
        var undoEntries = new List<(FileEntry Entry, List<TagSnapshot> Snapshots)>();

        foreach (var entry in targets)
        {
            if (onlyFillEmpty && EntryHasValue(entry, dlg.ResultTag))
            {
                skipped++;
                continue;
            }

            try
            {
                var snapshot = CaptureTag(entry, dlg.ResultTag);

                // Set() replaces any existing entry for this tag and adds it if not
                // present - safe for both "add new" and "overwrite existing" in one call.
                // Built fresh per file rather than reusing dlg.Result across files.
                var prop = PropertyBuilder.Build(dlg.ResultTag, dlg.ResultTypeName, dlg.ResultValueText);
                entry.Image.Properties.Set(prop);
                entry.IsDirty = true;

                // Always save immediately, same as CommitRowEdit - see its comment for why.
                SaveWithRetry(entry);
                entry.IsDirty = false;
                entry.RefreshGpsStatus();
                entry.RefreshFileMetadata();

                applied++;
                undoEntries.Add((entry, new List<TagSnapshot> { snapshot }));
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        PushUndo("Add Tag", undoEntries);
        RefreshCurrentTags();

        ShowStatus(multi
            ? $"Added tag to {applied} of {targets.Count} file(s) and saved."
                + (skipped > 0 ? $" ({skipped} already had a value, skipped)" : "")
            : applied > 0 ? $"Added tag to {targets[0].FileName} and saved."
                : skipped > 0 ? "Already had a value - skipped." : "");
        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems:\n" + string.Join("\n", errors),
                "Add tag errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void RemoveTag_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0) return;

        var selectedRows = TagGrid.SelectedItems.Cast<TagRow>().ToList();
        if (selectedRows.Count == 0) return;

        bool multi = targets.Count > 1;
        var errors = new List<string>();
        int applied = 0;
        var undoEntries = new List<(FileEntry Entry, List<TagSnapshot> Snapshots)>();

        foreach (var entry in targets)
        {
            try
            {
                var snapshots = selectedRows.Select(row => CaptureTag(entry, row.Tag)).ToList();

                foreach (var row in selectedRows)
                    entry.Image.Properties.Remove(row.Tag);

                entry.IsDirty = true;

                // Always save immediately, same as CommitRowEdit - see its comment for why.
                SaveWithRetry(entry);
                entry.IsDirty = false;
                entry.RefreshGpsStatus();
                entry.RefreshFileMetadata();

                applied++;
                undoEntries.Add((entry, snapshots));
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        PushUndo("Remove Tag(s)", undoEntries);
        RefreshCurrentTags(); // restores a blank placeholder row for GPS tags, if applicable

        ShowStatus(multi
            ? $"Removed tag(s) from {applied} of {targets.Count} file(s) and saved."
            : applied > 0 ? $"Removed tag(s) from {targets[0].FileName} and saved." : "");
        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems:\n" + string.Join("\n", errors),
                "Remove tag errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void FixSoftwareField_Click(object sender, RoutedEventArgs e)
    {
        var targets = SelectedEntries;
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Select a file first.", "No file selected");
            return;
        }

        bool multi = targets.Count > 1;
        var errors = new List<string>();
        int applied = 0;
        int skipped = 0;
        var undoEntries = new List<(FileEntry Entry, List<TagSnapshot> Snapshots)>();

        foreach (var entry in targets)
        {
            if (!entry.Image.Properties.Contains(ExifTag.Software) ||
                (entry.Image.Properties.Get(ExifTag.Software).ToString() ?? "")
                    .IndexOf("Adobe Photoshop", StringComparison.OrdinalIgnoreCase) < 0)
            {
                skipped++;
                continue;
            }

            try
            {
                var snapshot = CaptureTag(entry, ExifTag.Software);

                entry.Image.Properties.Set(new ExifAscii(ExifTag.Software, "Mark LaForest", Encoding.UTF8));
                entry.IsDirty = true;

                // Always save immediately, same as CommitRowEdit - see its comment for why.
                SaveWithRetry(entry);
                entry.IsDirty = false;

                applied++;
                undoEntries.Add((entry, new List<TagSnapshot> { snapshot }));
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.FileName}: {ex.Message}");
            }
        }

        PushUndo("Fix Software Field", undoEntries);
        RefreshCurrentTags();

        ShowStatus(multi
            ? $"Fixed Software field on {applied} of {targets.Count} file(s)."
                + (skipped > 0 ? $" ({skipped} didn't mention Adobe Photoshop, skipped)" : "")
            : applied > 0 ? "Software field fixed."
                : "Didn't mention Adobe Photoshop - left unchanged.");

        if (errors.Count > 0)
            MessageBox.Show(this, "Some files had problems:\n" + string.Join("\n", errors),
                "Fix Software field errors", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
