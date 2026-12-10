using System.Diagnostics;

namespace ExifBatchEditor.Remote;

// Manual bandwidth cap for SftpRemoteClient's upload loop - SSH.NET has no native speed-
// limit option the way FluentFTP's Config.UploadRateLimit does for FTP. After each chunk
// transferred, compares how much time SHOULD have elapsed to move that many bytes at the
// target rate against how much actually has, and sleeps the difference.
public sealed class SpeedLimiter
{
    private readonly long _bytesPerSecond;
    private long _totalBytes;
    private readonly Stopwatch _stopwatch = new();

    // bytesPerSecond <= 0 means unlimited - Throttle() becomes a no-op.
    public SpeedLimiter(long bytesPerSecond)
    {
        _bytesPerSecond = bytesPerSecond;
        if (_bytesPerSecond > 0) _stopwatch.Start();
    }

    public void Throttle(long bytesJustTransferred)
    {
        if (_bytesPerSecond <= 0) return;

        _totalBytes += bytesJustTransferred;
        long elapsedMs = _stopwatch.ElapsedMilliseconds;
        long expectedMsForBytesSoFar = _totalBytes * 1000 / _bytesPerSecond;
        if (expectedMsForBytesSoFar > elapsedMs)
            Thread.Sleep((int)(expectedMsForBytesSoFar - elapsedMs));
    }
}
