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

public record RemoteEntry(string Name, bool IsDirectory, long Size, DateTime Modified);

public interface IRemoteFileClient : IDisposable
{
    Task ConnectAsync(string host, int port, string username, string password);
    Task<List<RemoteEntry>> ListDirectoryAsync(string path);
    Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName);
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

    public async Task ConnectAsync(string host, int port, string username, string password)
    {
        _client = new AsyncFtpClient(host, username, password, port);
        await _client.AutoConnect();
    }

    public async Task<List<RemoteEntry>> ListDirectoryAsync(string path)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        var items = await _client.GetListing(path);
        return items
            .Select(i => new RemoteEntry(i.Name, i.Type == FtpObjectType.Directory, i.Size, i.Modified))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName)
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        string remotePath = remoteDirectory.TrimEnd('/') + "/" + remoteFileName;
        await _client.UploadFile(localPath, remotePath, FtpRemoteExists.Overwrite, createRemoteDir: true);
    }

    public void Dispose() => _client?.Dispose();
}

public sealed class SftpRemoteClient : IRemoteFileClient
{
    private SftpClient? _client;

    // SSH.NET's SftpClient API is synchronous - every call here runs on a background
    // thread via Task.Run so the UI thread is never blocked, same effect as FluentFTP's
    // native async client above.
    public Task ConnectAsync(string host, int port, string username, string password) => Task.Run(() =>
    {
        _client = new SftpClient(host, port, username, password);
        _client.Connect();
    });

    public Task<List<RemoteEntry>> ListDirectoryAsync(string path) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        IEnumerable<ISftpFile> items = _client.ListDirectory(path);
        return items
            .Where(i => i.Name != "." && i.Name != "..")
            .Select(i => new RemoteEntry(i.Name, i.IsDirectory, i.Length, i.LastWriteTime))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    });

    public Task UploadFileAsync(string localPath, string remoteDirectory, string remoteFileName) => Task.Run(() =>
    {
        if (_client == null) throw new InvalidOperationException("Not connected.");
        string remotePath = remoteDirectory.TrimEnd('/') + "/" + remoteFileName;
        using var stream = File.OpenRead(localPath);
        _client.UploadFile(stream, remotePath, canOverride: true);
    });

    public void Dispose() => _client?.Dispose();
}
