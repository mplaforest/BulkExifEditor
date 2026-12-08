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
    // useEncryption only affects FTP (forces explicit FTPS/AUTH TLS vs plain unencrypted
    // FTP) - SftpRemoteClient ignores it since SSH is inherently always encrypted. Kept on
    // the shared interface rather than only on FtpRemoteClient so MainWindow doesn't need
    // to special-case which concrete type it's holding.
    Task ConnectAsync(string host, int port, string username, string password, bool useEncryption = true);
    Task<List<RemoteEntry>> ListDirectoryAsync(string path);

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
    private bool _useEncryption = true;

    public async Task ConnectAsync(string host, int port, string username, string password, bool useEncryption = true)
    {
        _host = host; _port = port; _username = username; _password = password; _useEncryption = useEncryption;
        _client = new AsyncFtpClient(host, username, password, port);
        // Explicit (not just relying on FluentFTP's own default) so a wrong-protocol or
        // unreachable server fails within a predictable, bounded time with a clear error,
        // rather than hanging in an ambiguous "Connecting..." state - this matters most
        // for SFTP below, whose underlying TCP connect can otherwise hang far longer than
        // feels "stuck" if the port silently drops packets instead of refusing them.
        _client.Config.ConnectTimeout = 15000;
        // Explicit AUTH TLS (FTPS) rather than leaving it to FluentFTP's own auto-
        // detection - guarantees the connection is actually encrypted (and fails clearly
        // if the server can't do TLS) instead of silently negotiating plaintext whenever
        // auto-detection decides that's good enough. EncryptionMode.None for the opt-out
        // case (legacy servers with no TLS support at all).
        _client.Config.EncryptionMode = useEncryption ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        if (useEncryption)
        {
            // Shared-hosting FTPS endpoints (e.g. a provider's "secureNNN.host.com") very
            // commonly present a cert that's valid but doesn't perfectly chain/match by
            // .NET's default rules (shared across many customers, not issued per-domain) -
            // relaxing validation trades some MITM protection for not failing closed on a
            // real, working server. The connection itself is still encrypted either way.
            _client.Config.ValidateAnyCertificate = true;
        }
        await _client.Connect();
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

    public async Task<IRemoteFileClient> CloneAsync()
    {
        var clone = new FtpRemoteClient();
        await clone.ConnectAsync(_host, _port, _username, _password, _useEncryption);
        return clone;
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

    // SSH.NET's SftpClient API is synchronous - every call here runs on a background
    // thread via Task.Run so the UI thread is never blocked, same effect as FluentFTP's
    // native async client above. useEncryption is ignored here - SSH is always encrypted,
    // there's no "plain SFTP" to opt out of the way FTPS vs plain FTP works.
    public Task ConnectAsync(string host, int port, string username, string password, bool useEncryption = true) => Task.Run(() =>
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
        using var stream = File.OpenRead(localPath);
        if (bytesProgress == null)
            _client.UploadFile(stream, remotePath, canOverride: true);
        else
            _client.UploadFile(stream, remotePath, canOverride: true, uploaded => bytesProgress.Report((long)uploaded));
    });

    public async Task<IRemoteFileClient> CloneAsync()
    {
        var clone = new SftpRemoteClient();
        await clone.ConnectAsync(_host, _port, _username, _password);
        return clone;
    }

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
