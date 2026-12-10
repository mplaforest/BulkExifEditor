using System.IO;
using FluentFTP;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace ExifBatchEditor.Remote;

public enum RemoteProtocol
{
    Ftp,
    Sftp,
}

// Permissions is the raw unix-style "rwxr-xr-x" string when the server/protocol provides
// one, or "" when it doesn't (e.g. some FTP servers never report this) - shown as "-" in
// the UI in that case rather than left blank, so it's clear it was looked for and absent.
public record RemoteEntry(string Name, bool IsDirectory, long Size, DateTime Modified, string Permissions);

public interface IRemoteFileClient : IDisposable
{
    Task ConnectAsync(string host, int port, string username, string password);

    // True once connected if the connection actually ended up encrypted - for FTP, FTPS
    // negotiated via AutoConnect() (reflects FluentFTP's own IsEncrypted, checked AFTER
    // connecting - AutoConnect decides this itself, there's nothing to request here).
    // Always true for SFTP (SSH is inherently encrypted, there's no "plain SFTP" to fall
    // back to). Meaningless before ConnectAsync succeeds.
    bool IsSecure { get; }

    Task<List<RemoteEntry>> ListDirectoryAsync(string path);

    // Used by ServersWindow to validate a Default Path before saving it - a plain
    // ListDirectoryAsync on a non-existent path isn't reliable for this (some FTP servers
    // return an empty listing rather than an error for a missing directory), so this
    // needs its own dedicated existence check rather than reusing the listing call.
    Task<bool> DirectoryExistsAsync(string path);

    // bytesProgress, if given, reports CUMULATIVE bytes transferred for this one file
    // (0..file size) - used to drive the aggregate upload progress bar across however
    // many files/connections are uploading at once (see MainWindow.UploadDroppedFilesAsync).
    Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName, IProgress<long>? bytesProgress = null);

    // Opens an ADDITIONAL, independently-connected client using the same credentials, so
    // multiple files can upload over separate connections in parallel - both FluentFTP and
    // SSH.NET's clients are documented as not safe for concurrent use from a single
    // instance, so real parallelism needs real separate connections, not just separate
    // Tasks sharing one.
    Task<IRemoteFileClient> CloneAsync();

    Task DeleteAsync(string path, bool isDirectory);

    Task CreateDirectoryAsync(string path);

    // newName is just the new leaf name (no path) - stays in the same directory as path.
    Task RenameAsync(string path, string newName);
}

public static class RemoteFileClientFactory
{
    public static IRemoteFileClient Create(RemoteProtocol protocol) => protocol switch
    {
        RemoteProtocol.Ftp => new FtpRemoteClient(),
        RemoteProtocol.Sftp => new SftpRemoteClient(),
        _ => throw new NotSupportedException($"Unsupported protocol: {protocol}"),
    };
}

public sealed class FtpRemoteClient : IRemoteFileClient
{
    private AsyncFtpClient? _client;
    private string _host = "";
    private int _port;
    private string _username = "";
    private string _password = "";

    public bool IsSecure => _client?.IsEncrypted ?? false;

    public async Task ConnectAsync(string host, int port, string username, string password)
    {
        _host = host; _port = port; _username = username; _password = password;
        _client = new AsyncFtpClient(host, username, password, port);
        // Explicit (not just relying on FluentFTP's own default) so a wrong-protocol or
        // unreachable server fails within a predictable, bounded time with a clear error,
        // rather than hanging in an ambiguous "Connecting..." state - this matters most
        // for SFTP below, whose underlying TCP connect can otherwise hang far longer than
        // feels "stuck" if the port silently drops packets instead of refusing them.
        _client.Config.ConnectTimeout = 15000;
        // Shared-hosting FTPS endpoints (e.g. a provider's "secureNNN.host.com") very
        // commonly present a cert that's valid but doesn't perfectly chain/match by .NET's
        // default rules (shared across many customers, not issued per-domain) - relaxing
        // validation trades some MITM protection for not failing closed on a real, working
        // server. Harmless when the connection ends up unencrypted (nothing to validate).
        _client.Config.ValidateAnyCertificate = true;

        var settings = TransferSettings.Load();
        // FluentFTP's FtpDataType only has ASCII/Binary (no true "auto-detect" value) -
        // Auto and Binary end up equivalent here, which also happens to be FluentFTP's own
        // default. ASCII has no real use case for this app (it only ever transfers photo/
        // binary files) but is exposed in the Transfer menu for parity since it was asked
        // for explicitly.
        var dataType = settings.DataType == TransferDataType.Ascii ? FtpDataType.ASCII : FtpDataType.Binary;
        _client.Config.UploadDataType = dataType;
        _client.Config.DownloadDataType = dataType;
        if (settings.SpeedLimitEnabled)
        {
            _client.Config.UploadRateLimit = (uint)settings.UploadLimitKiBs;
            _client.Config.DownloadRateLimit = (uint)settings.DownloadLimitKiBs;
        }

        // AutoConnect (not a forced EncryptionMode) auto-detects whether the server offers
        // a certificate and uses FTPS if so, plain FTP if not - "smart enough to recognize
        // when FTPS is available" per explicit request, rather than a user-facing toggle.
        await _client.AutoConnect();
    }

    public async Task<List<RemoteEntry>> ListDirectoryAsync(string path)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        var items = await _client.GetListing(path);
        return items
            .Select(i => new RemoteEntry(i.Name, i.Type == FtpObjectType.Directory, i.Size, i.Modified, i.RawPermissions ?? ""))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName, IProgress<long>? bytesProgress = null)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        string remotePath = remoteDirectory.TrimEnd('/') + "/" + remoteFileName;
        IProgress<FtpProgress>? progress = bytesProgress == null
            ? null
            : new Progress<FtpProgress>(p => bytesProgress.Report(p.TransferredBytes));
        await _client.UploadFile(localPath, remotePath, FtpRemoteExists.Overwrite, createRemoteDir: true, progress: progress);
    }

    public async Task<bool> DirectoryExistsAsync(string path)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        return await _client.DirectoryExists(path);
    }

    public async Task<IRemoteFileClient> CloneAsync()
    {
        var clone = new FtpRemoteClient();
        await clone.ConnectAsync(_host, _port, _username, _password);
        return clone;
    }

    public async Task DeleteAsync(string path, bool isDirectory)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        if (isDirectory) await _client.DeleteDirectory(path);
        else await _client.DeleteFile(path);
    }

    public async Task RenameAsync(string path, string newName)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        int lastSlash = path.TrimEnd('/').LastIndexOf('/');
        string dir = lastSlash <= 0 ? "" : path[..lastSlash];
        await _client.Rename(path, dir + "/" + newName);
    }

    public async Task CreateDirectoryAsync(string path)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        await _client.CreateDirectory(path);
    }

    public void Dispose() => _client?.Dispose();
}

public sealed class SftpRemoteClient : IRemoteFileClient
{
    private SftpClient? _client;
    private string _host = "";
    private int _port;
    private string _username = "";
    private string _password = "";

    public bool IsSecure => true;

    // SSH.NET's SftpClient API is synchronous - every call here runs on a background
    // thread via Task.Run so the UI thread is never blocked, same effect as FluentFTP's
    // native async client above.
    public Task ConnectAsync(string host, int port, string username, string password) => Task.Run(() =>
    {
        _host = host; _port = port; _username = username; _password = password;
        _client = new SftpClient(host, port, username, password);
        // Same reasoning as FtpRemoteClient's ConnectTimeout - a wrong port/protocol
        // combination (e.g. a server that only speaks FTP, not SSH) often means the TCP
        // handshake itself just never completes, which can otherwise hang far longer than
        // feels like "the app is actually trying."
        _client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(15);
        _client.Connect();
    });

    public Task<List<RemoteEntry>> ListDirectoryAsync(string path) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        IEnumerable<ISftpFile> items = _client.ListDirectory(path);
        return items
            .Where(i => i.Name != "." && i.Name != "..")
            .Select(i => new RemoteEntry(i.Name, i.IsDirectory, i.Length, i.LastWriteTime, FormatUnixPermissions(i.Attributes)))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    });

    public Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName, IProgress<long>? bytesProgress = null) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        string remotePath = remoteDirectory.TrimEnd('/') + "/" + remoteFileName;
        var settings = TransferSettings.Load();
        // SSH.NET has no native rate-limit option (unlike FluentFTP's Config.
        // UploadRateLimit) - SpeedLimiter throttles manually from the same cumulative-
        // bytes-uploaded callback already used for progress reporting below.
        var limiter = new SpeedLimiter(settings.SpeedLimitEnabled ? settings.UploadLimitKiBs * 1024L : 0);
        ulong lastUploaded = 0;
        using var stream = File.OpenRead(localPath);
        _client.UploadFile(stream, remotePath, canOverride: true, uploaded =>
        {
            limiter.Throttle((long)(uploaded - lastUploaded));
            lastUploaded = uploaded;
            bytesProgress?.Report((long)uploaded);
        });
    });

    public async Task<IRemoteFileClient> CloneAsync()
    {
        var clone = new SftpRemoteClient();
        await clone.ConnectAsync(_host, _port, _username, _password);
        return clone;
    }

    public Task DeleteAsync(string path, bool isDirectory) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        if (isDirectory) _client.DeleteDirectory(path);
        else _client.DeleteFile(path);
    });

    public Task RenameAsync(string path, string newName) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        int lastSlash = path.TrimEnd('/').LastIndexOf('/');
        string dir = lastSlash <= 0 ? "" : path[..lastSlash];
        _client.RenameFile(path, dir + "/" + newName);
    });

    public Task CreateDirectoryAsync(string path) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        _client.CreateDirectory(path);
    });

    // SftpClient.Exists() alone would also match a plain FILE with this exact path - the
    // IsDirectory check is what actually confirms it's a directory, not just "something is
    // there".
    public Task<bool> DirectoryExistsAsync(string path) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        return _client.Exists(path) && _client.GetAttributes(path).IsDirectory;
    });

    public void Dispose() => _client?.Dispose();

    private static string FormatUnixPermissions(SftpFileAttributes a)
    {
        char R(bool b) => b ? 'r' : '-';
        char W(bool b) => b ? 'w' : '-';
        char X(bool b) => b ? 'x' : '-';
        return new string(new[]
        {
            R(a.OwnerCanRead), W(a.OwnerCanWrite), X(a.OwnerCanExecute),
            R(a.GroupCanRead), W(a.GroupCanWrite), X(a.GroupCanExecute),
            R(a.OthersCanRead), W(a.OthersCanWrite), X(a.OthersCanExecute),
        });
    }
}
