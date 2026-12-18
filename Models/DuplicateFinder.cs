using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ExifLibrary;

namespace ExifBatchEditor.Models;

// Scans a directory for photos that appear to be the same picture, using more than just
// the filename: file size is a hard requirement, and a timestamp match is required too -
// preferring EXIF DateTimeOriginal when present (it travels with the file's actual bytes
// and survives copies/moves), falling back to the OS creation time only when neither side
// has a usable EXIF timestamp. Filesystem creation time is deliberately NOT trusted as a
// hard requirement on its own - Windows commonly resets it to "now" on an ordinary copy or
// move while leaving the embedded EXIF untouched, so two real copies of the same photo can
// easily end up with wildly different creation times despite being identical. Pixel
// dimensions/Make/Model/GPS further corroborate a match when present on both files but
// never block one when absent on either side - real-world EXIF content varies in what's
// actually present, so treating a missing field as a mismatch would throw away real
// duplicates.
public static class DuplicateFinder
{
    private sealed class Candidate
    {
        public required FileEntry Entry;
        public long FileSize;
        public DateTime CreationTime; // truncated to the second - see BuildCandidate
        public DateTime? DateTimeOriginal;
        public int? PixelWidth;
        public int? PixelHeight;
        public string? Make;
        public string? Model;
        public double? GpsLat;
        public double? GpsLon;
    }

    // Runs synchronously - callers should wrap this in Task.Run, same convention as
    // LoadFilesAsync's own per-file Task.Run calls, since this does real file I/O (EXIF
    // parsing + thumbnail decode for every candidate file).
    // Returns the duplicate groups (2+ files each - a file with no match is never
    // returned) plus any per-file read errors, so a handful of corrupt files don't abort
    // the whole scan.
    public static (List<List<FileEntry>> Groups, List<string> Errors) FindDuplicateGroups(
        string rootDirectory, bool recursive, IProgress<(int Done, int Total)>? progress = null)
    {
        var errors = new List<string>();
        var paths = ListJpegFiles(rootDirectory, recursive, errors);
        if (paths == null) return (new List<List<FileEntry>>(), errors);

        var candidates = new List<Candidate>();
        int done = 0;
        foreach (var path in paths)
        {
            try
            {
                candidates.Add(BuildCandidate(new FileEntry(path)));
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
            done++;
            progress?.Report((done, paths.Count));
        }

        var groups = GroupCandidates(candidates)
            .Select(g => g.Select(c => c.Entry).ToList())
            .ToList();
        return (groups, errors);
    }

    // The Block-Level Scan button's full re-scan - independent of FindDuplicateGroups
    // above (which stays exactly as it was), every file under rootDirectory (any type,
    // not just photos - unlike the metadata scan, exact content hashing needs no EXIF to
    // compare, so there is no reason to restrict it to images) gets hashed and grouped by
    // EXACT byte-for-byte content match, no metadata involved at all. Slower than the
    // metadata scan (reads every byte of every file instead of just the EXIF header + a
    // thumbnail decode) but definitive - the real ground truth the metadata scan is only
    // ever approximating. Returns plain paths rather than FileEntry (which requires a
    // file ExifLibrary can open as an image) specifically so a non-photo duplicate - a
    // PDF, a video, anything - doesn't get rejected as an "error" just for not being a
    // photo; DuplicateFileItem's path-only constructor displays these using a plain file
    // read instead of FileEntry's image-only one.
    public static (List<List<string>> Groups, List<string> Errors) FindDuplicateGroupsByHash(
        string rootDirectory, bool recursive, IProgress<(int Done, int Total)>? progress = null)
    {
        var errors = new List<string>();
        var paths = ListAllFiles(rootDirectory, recursive, errors);
        if (paths == null) return (new List<List<string>>(), errors);

        var byHash = new Dictionary<string, List<string>>();
        int done = 0;
        foreach (var path in paths)
        {
            try
            {
                string hash = ComputeFileHash(path);
                if (!byHash.TryGetValue(hash, out var list)) byHash[hash] = list = new List<string>();
                list.Add(path);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
            done++;
            progress?.Report((done, paths.Count));
        }

        var groups = byHash.Values.Where(g => g.Count >= 2).ToList();
        return (groups, errors);
    }

    private static List<string>? ListJpegFiles(string rootDirectory, bool recursive, List<string> errors)
    {
        try
        {
            return Directory.EnumerateFiles(rootDirectory, "*.*",
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            errors.Add($"Could not list files in \"{rootDirectory}\": {ex.Message}");
            return null;
        }
    }

    private static List<string>? ListAllFiles(string rootDirectory, bool recursive, List<string> errors)
    {
        try
        {
            return Directory.EnumerateFiles(rootDirectory, "*.*",
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .ToList();
        }
        catch (Exception ex)
        {
            errors.Add($"Could not list files in \"{rootDirectory}\": {ex.Message}");
            return null;
        }
    }

    // Full byte-for-byte content hash. Run via Task.Run by the caller, same convention as
    // everything else that does real file I/O in this class.
    public static string ComputeFileHash(string path)
    {
        using var sha256 = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }

    private static Candidate BuildCandidate(FileEntry entry)
    {
        var info = new FileInfo(entry.FilePath);
        var image = entry.Image;

        DateTime? dateTimeOriginal = null;
        if (image.Properties.Contains(ExifTag.DateTimeOriginal))
        {
            try
            {
                if (image.Properties.Get(ExifTag.DateTimeOriginal).Value is DateTime dt) dateTimeOriginal = dt;
            }
            catch { /* malformed tag - treat as absent, same tolerance as the rest of this scan */ }
        }

        double? gpsLat = null, gpsLon = null;
        if (MainWindow.TryGetGpsPoint(entry, out double lat, out double lon)) { gpsLat = lat; gpsLon = lon; }

        return new Candidate
        {
            Entry = entry,
            FileSize = info.Length,
            // Truncated to the second - NTFS creation time carries more precision than is
            // meaningful here, and EXIF timestamps are second-precision anyway.
            CreationTime = new DateTime(
                info.CreationTimeUtc.Ticks - info.CreationTimeUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc),
            DateTimeOriginal = dateTimeOriginal,
            PixelWidth = TryGetInt(image, ExifTag.PixelXDimension),
            PixelHeight = TryGetInt(image, ExifTag.PixelYDimension),
            Make = TryGetString(image, ExifTag.Make),
            Model = TryGetString(image, ExifTag.Model),
            GpsLat = gpsLat,
            GpsLon = gpsLon,
        };
    }

    private static int? TryGetInt(ImageFile image, ExifTag tag)
    {
        if (!image.Properties.Contains(tag)) return null;
        try { return Convert.ToInt32(image.Properties.Get(tag).Value); }
        catch { return null; }
    }

    private static string? TryGetString(ImageFile image, ExifTag tag)
    {
        if (!image.Properties.Contains(tag)) return null;
        try
        {
            string? s = image.Properties.Get(tag).Value?.ToString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        catch { return null; }
    }

    // Groups by file size first (cheap, highly discriminating on its own since exact
    // byte-size matches are already uncommon among unrelated photos), then within each
    // bucket only merges files whose remaining fields don't actively disagree - union-find
    // rather than a flat bucket-is-a-group assumption, since match isn't guaranteed
    // transitive once missing fields are involved (A might match B via fields missing on
    // both, while B matches C on a different set - without this, a bucket could wrongly
    // merge two genuinely different same-size files).
    private static List<List<Candidate>> GroupCandidates(List<Candidate> candidates)
    {
        var result = new List<List<Candidate>>();

        foreach (var bucket in candidates.GroupBy(c => c.FileSize))
        {
            var items = bucket.ToList();
            if (items.Count < 2) continue;

            int[] parent = Enumerable.Range(0, items.Count).ToArray();
            int Find(int i) => parent[i] == i ? i : (parent[i] = Find(parent[i]));
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }

            for (int i = 0; i < items.Count; i++)
                for (int j = i + 1; j < items.Count; j++)
                    if (IsCorroborated(items[i], items[j]))
                        Union(i, j);

            foreach (var component in Enumerable.Range(0, items.Count).GroupBy(Find))
            {
                var group = component.Select(i => items[i]).ToList();
                if (group.Count >= 2) result.Add(group);
            }
        }

        return result;
    }

    // A field present on BOTH sides that disagrees vetoes the match; missing on either
    // side is simply skipped, never counted against it. The one exception is timestamps
    // (see TimestampsAgree) - that check is never skipped, since file size alone isn't
    // quite enough confirmation on its own.
    private static bool IsCorroborated(Candidate a, Candidate b)
    {
        if (!TimestampsAgree(a, b)) return false;
        if (Disagrees(a.PixelWidth, b.PixelWidth)) return false;
        if (Disagrees(a.PixelHeight, b.PixelHeight)) return false;
        if (a.Make != null && b.Make != null && !string.Equals(a.Make, b.Make, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Model != null && b.Model != null && !string.Equals(a.Model, b.Model, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.GpsLat.HasValue && b.GpsLat.HasValue && Math.Abs(a.GpsLat.Value - b.GpsLat.Value) > 0.0001) return false;
        if (a.GpsLon.HasValue && b.GpsLon.HasValue && Math.Abs(a.GpsLon.Value - b.GpsLon.Value) > 0.0001) return false;
        return true;
    }

    private static bool Disagrees<T>(T? a, T? b) where T : struct, IEquatable<T> =>
        a.HasValue && b.HasValue && !a.Value.Equals(b.Value);

    // EXIF DateTimeOriginal travels with the file's actual bytes, so when it's present on
    // both sides it's the decisive, reliable signal - including overriding a filesystem
    // creation-time mismatch, which it commonly disagrees with for entirely innocent
    // reasons (Windows resets a file's creation time to "now" on copy/move in the common
    // case, while LEAVING the embedded EXIF untouched - confirmed against a real user
    // report where two copies of the same photo, proven identical by matching EXIF
    // DateTimeOriginal, had creation timestamps three years apart). Only falls back to
    // filesystem creation time when there's no usable EXIF timestamp on either side to
    // compare instead - some signal is still better than file size alone.
    private static bool TimestampsAgree(Candidate a, Candidate b)
    {
        if (a.DateTimeOriginal.HasValue && b.DateTimeOriginal.HasValue)
            return a.DateTimeOriginal.Value == b.DateTimeOriginal.Value;
        return a.CreationTime == b.CreationTime;
    }
}
