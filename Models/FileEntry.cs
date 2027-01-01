using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ExifBatchEditor.Imaging;
using ExifLibrary;

namespace ExifBatchEditor.Models;

public enum RotationKind { Left90, Right90, Flip180 }

public class FileEntry : INotifyPropertyChanged
{
    private const int ThumbnailPixelWidth = 48;

    private bool _isDirty;

    public string FilePath { get; private set; }
    public string FileName => Path.GetFileName(FilePath);
    public ImageFile Image { get; private set; }
    public BitmapSource? Thumbnail { get; private set; }

    // Edit panel slider state - see PhotoEditState for why this is in-memory-only until
    // SaveEdit() bakes it into the actual file.
    public PhotoEditState Edit { get; } = new();

    private float[]? _cachedGrainNoise;
    private int _cachedGrainNoisePixelCount = -1;

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty == value) return;
            _isDirty = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    public string DisplayName => IsDirty ? FileName + " *" : FileName;

    // Drives the small GPS status badge in the file list (see MainWindow.xaml) - kept up
    // to date by calling RefreshGpsStatus() after any edit that could add/remove GPS
    // tags (GPS field edits, Add Tag, Remove Tag, map-click-to-set-location).
    public bool HasGps { get; private set; }
    public bool MissingGps => !HasGps;

    public FileEntry(string path)
    {
        FilePath = path;
        Image = LoadImageFile(path);
        Thumbnail = TryLoadThumbnail(path, GetOrientation(Image));
        HasGps = ComputeHasGps(Image);
    }

    // Some cameras/software write a non-standard trailing "Z" (Zulu/UTC marker) directly
    // after an EXIF date/time tag's value - e.g. "2007:09:16 02:03:58Z" instead of the
    // spec's plain "YYYY:MM:DD HH:MM:SS" - which ExifLibNet's own ToDateTime parser cannot
    // handle (it throws FormatException trying to int.Parse the seconds substring with the
    // stray Z still attached). That single bad tag aborts ExifLibNet's ENTIRE EXIF parse,
    // not just that one property, so the whole file would otherwise fail to load. Confirmed
    // against two real files that hit exactly this (FormatException: "The input string
    // '58Z'/'17Z' was not in a correct format"). Falls back to loading from a SANITIZED
    // in-memory copy (the real file on disk is never touched) only when the normal load
    // throws this specific error - anything else still surfaces as a real load failure.
    private static ImageFile LoadImageFile(string path)
    {
        try
        {
            return ImageFile.FromFile(path);
        }
        catch (FormatException)
        {
            byte[] sanitized = SanitizeExifDateTimeFields(File.ReadAllBytes(path));
            using var stream = new MemoryStream(sanitized);
            return ImageFile.FromStream(stream);
        }
    }

    // Scans for the canonical 19-byte EXIF datetime payload "YYYY:MM:DD HH:MM:SS" anywhere
    // in the file and, if the very next byte is a literal 'Z', overwrites just that one byte
    // with a null terminator. Overwriting in place (never inserting/removing bytes) keeps
    // every other byte offset in the file valid - JPEG/EXIF IFDs are full of absolute/
    // relative offsets that a length change would silently corrupt.
    private static byte[] SanitizeExifDateTimeFields(byte[] data)
    {
        var result = (byte[])data.Clone();
        for (int i = 0; i + 19 < result.Length; i++)
        {
            if (result[i + 19] == (byte)'Z' && IsCanonicalDateTime(result, i))
                result[i + 19] = 0;
        }
        return result;
    }

    private static bool IsCanonicalDateTime(byte[] data, int offset)
    {
        bool Digit(int i) => data[offset + i] is >= (byte)'0' and <= (byte)'9';
        bool Ch(int i, char c) => data[offset + i] == (byte)c;
        return Digit(0) && Digit(1) && Digit(2) && Digit(3) && Ch(4, ':') &&
               Digit(5) && Digit(6) && Ch(7, ':') &&
               Digit(8) && Digit(9) && Ch(10, ' ') &&
               Digit(11) && Digit(12) && Ch(13, ':') &&
               Digit(14) && Digit(15) && Ch(16, ':') &&
               Digit(17) && Digit(18);
    }

    private static bool ComputeHasGps(ImageFile image) =>
        image.Properties.Contains(ExifTag.GPSLatitude) && image.Properties.Contains(ExifTag.GPSLongitude);

    public void RefreshGpsStatus()
    {
        bool has = ComputeHasGps(Image);
        if (has == HasGps) return;
        HasGps = has;
        OnPropertyChanged(nameof(HasGps));
        OnPropertyChanged(nameof(MissingGps));
    }

    // File Size/Last Modified shown in the file list (see MainWindow.xaml) - both read
    // fresh from disk on every binding pull rather than being cached fields, so this just
    // needs to raise PropertyChanged after anything that actually touches the file on
    // disk (saves, rotations, renames) for the UI to pick up the new values.
    public string FileSizeText
    {
        get
        {
            try { return FormatFileSize(new FileInfo(FilePath).Length); }
            catch { return "?"; }
        }
    }

    public string FileTypeText
    {
        get
        {
            string ext = Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant();
            return ext.Length == 0 ? "?" : ext;
        }
    }

    public string LastModifiedText
    {
        get
        {
            try { return File.GetLastWriteTime(FilePath).ToString("yyyy-MM-dd HH:mm"); }
            catch { return "?"; }
        }
    }

    public static string FormatFileSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{size:0} {units[unit]}" : $"{size:0.#} {units[unit]}";
    }

    public void RefreshFileMetadata()
    {
        OnPropertyChanged(nameof(FileSizeText));
        OnPropertyChanged(nameof(FileTypeText));
        OnPropertyChanged(nameof(LastModifiedText));
    }

    private static int GetOrientation(ImageFile image)
    {
        try
        {
            if (!image.Properties.Contains(ExifTag.Orientation)) return 1;
            object? value = image.Properties.Get(ExifTag.Orientation).Value;
            return value == null ? 1 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 1;
        }
    }

    private static BitmapSource? TryLoadThumbnail(string path, int orientation) =>
        TryLoadBitmap(path, ThumbnailPixelWidth, orientation);

    // Reads EXIF orientation directly from a path, without needing an already-loaded
    // FileEntry/ImageFile - used by DuplicateFileItem's path-only constructor (Block
    // Search can hand it a file that isn't a photo at all, which ImageFile.FromFile can't
    // open; this just falls back to upright/1 in that case rather than throwing).
    internal static int TryGetOrientationFromPath(string path)
    {
        try { return GetOrientation(ImageFile.FromFile(path)); }
        catch { return 1; }
    }

    // Decoded on demand (not precomputed/cached like Thumbnail) since it's only needed
    // while the file list's hover-preview panel is showing this entry - re-reads
    // orientation fresh in case the EXIF tag was edited since this entry was loaded.
    public BitmapSource? LoadPreview(int pixelWidth) =>
        TryLoadBitmap(FilePath, pixelWidth, GetOrientation(Image));

    // Full native resolution, no downscaling - used by the Edit panel's Save pipeline so
    // the baked-in adjustments apply to the real image, not the small preview.
    public BitmapSource? LoadFullResolutionBitmap() =>
        TryLoadBitmap(FilePath, 0, GetOrientation(Image));

    // Internal (not private) so DuplicateFileItem's path-only constructor can reuse this
    // exact decode path for a file that may not have an ImageFile/FileEntry at all.
    internal static BitmapSource? TryLoadBitmap(string path, int pixelWidth, int orientation)
    {
        try
        {
            var bitmap = new BitmapImage();
            // Read into memory (via a FileStream + OnLoad caching) rather than pointing
            // UriSource at the file directly - otherwise WPF keeps a handle open and
            // saving changes back to the same path later fails with a sharing violation.
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                if (pixelWidth > 0) bitmap.DecodePixelWidth = pixelWidth;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }

            BitmapSource result = ApplyOrientation(bitmap, orientation);
            result.Freeze();
            return result;
        }
        catch
        {
            return null;
        }
    }

    // Stable (doesn't "swim" between unrelated slider tweaks) grain noise for the live
    // preview, regenerated only if a different pixel count is requested (e.g. the
    // preview panel was resized). The actual save pipeline generates its own full-
    // resolution noise separately (see SaveEdit) since the pixel counts differ.
    public float[] GetOrCreatePreviewGrainNoise(int pixelCount)
    {
        if (_cachedGrainNoise == null || _cachedGrainNoisePixelCount != pixelCount)
        {
            _cachedGrainNoise = PhotoAdjustments.GenerateGrainNoise(pixelCount, FilePath.GetHashCode());
            _cachedGrainNoisePixelCount = pixelCount;
        }
        return _cachedGrainNoise;
    }

    // Bakes the current Edit slider values into the actual file's pixels at full
    // resolution, re-attaches the existing EXIF metadata (the pixel encode step below
    // doesn't carry it), overwrites the file, then resets Edit back to neutral - once
    // baked in, the adjusted pixels ARE the new "original," so there's nothing left to
    // represent as a pending edit. Returns an error message on failure, or null on
    // success. No-ops (returns null immediately) if nothing was actually changed.
    public string? SaveEdit()
    {
        if (!Edit.HasAnyEdit) return null;

        string? tempPath = null;
        try
        {
            BitmapSource? original = LoadFullResolutionBitmap();
            if (original == null) return "Could not re-read the original image to apply edits to.";

            float[] grainNoise = PhotoAdjustments.GenerateGrainNoise(
                original.PixelWidth * original.PixelHeight, FilePath.GetHashCode());
            WriteableBitmap adjusted = PhotoAdjustments.Apply(original, Edit, grainNoise);

            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(adjusted));

            // Encode to a temp file first (not directly over FilePath) so a mid-write
            // failure can't corrupt the original, and so ImageFile.FromFile below has a
            // normal file to open rather than needing a from-stream overload.
            tempPath = FilePath + ".newpixels.tmp";
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
                encoder.Save(fs);

            var newImage = ImageFile.FromFile(tempPath);
            foreach (var prop in Image.Properties)
                newImage.Properties.Set(prop);

            SaveImageWithRetry(newImage, FilePath);

            Image = newImage;
            Edit.Reset();
            IsDirty = false;
            OnPropertyChanged(nameof(Image));
            RefreshFileMetadata();
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not save edited image: {ex.Message}";
        }
        finally
        {
            if (tempPath != null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup only */ }
            }
        }
    }

    // Mirrors MainWindow.xaml.cs's SaveWithRetry pattern (transient IOException from
    // antivirus/cloud-sync briefly holding the file).
    private static void SaveImageWithRetry(ImageFile image, string path)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                image.Save(path);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    // Standard EXIF orientation values 1-8: apply the matching flip/rotate so the
    // thumbnail displays right-side up regardless of how the camera held the sensor.
    private static BitmapSource ApplyOrientation(BitmapSource source, int orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => Group(new ScaleTransform(-1, 1), new RotateTransform(270)),
            6 => new RotateTransform(90),
            7 => Group(new ScaleTransform(-1, 1), new RotateTransform(90)),
            8 => new RotateTransform(270),
            _ => null,
        };

        if (transform == null) return source;

        var transformed = new TransformedBitmap(source, transform);
        transformed.Freeze();
        return transformed;
    }

    private static Transform Group(params Transform[] transforms)
    {
        var group = new TransformGroup();
        foreach (var t in transforms) group.Children.Add(t);
        return group;
    }

    // Rotating by rewriting the EXIF Orientation tag (not the pixels) is lossless and
    // instant - the same trick most photo tools use for JPEGs - since this app's own
    // thumbnail/preview rendering (GetOrientation/ApplyOrientation above) already
    // respects that tag to display the photo right-side-up. Each table below composes
    // "apply this rotation to however the photo currently displays" with whatever
    // raw-pixel orientation it already had, landing on the single new Orientation value
    // that represents the combined transform. The {1,3,6,8} and {2,4,5,7} orientation
    // values each form their own closed 4-cycle under repeated 90 rotation (the second
    // set is the mirrored equivalents) - verified by hand before shipping this.
    private static readonly Dictionary<int, int> Rotate90CwTable = new()
    {
        [1] = 6, [2] = 7, [3] = 8, [4] = 5, [5] = 2, [6] = 3, [7] = 4, [8] = 1,
    };
    private static readonly Dictionary<int, int> Rotate90CcwTable = new()
    {
        [1] = 8, [2] = 5, [3] = 6, [4] = 7, [5] = 4, [6] = 1, [7] = 2, [8] = 3,
    };
    private static readonly Dictionary<int, int> Rotate180Table = new()
    {
        [1] = 3, [2] = 4, [3] = 1, [4] = 2, [5] = 7, [6] = 8, [7] = 5, [8] = 6,
    };

    // Returns an error message on failure, or null on success.
    public string? Rotate(RotationKind kind)
    {
        var table = kind switch
        {
            RotationKind.Left90 => Rotate90CcwTable,
            RotationKind.Right90 => Rotate90CwTable,
            RotationKind.Flip180 => Rotate180Table,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        int next = table[GetOrientation(Image)];

        try
        {
            Image.Properties.Set(new ExifUShort(ExifTag.Orientation, (ushort)next));
            IsDirty = true;
            SaveImageWithRetry(Image, FilePath);
            IsDirty = false;

            Thumbnail = TryLoadThumbnail(FilePath, GetOrientation(Image));
            OnPropertyChanged(nameof(Thumbnail));
            RefreshFileMetadata();
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not rotate: {ex.Message}";
        }
    }

    // Renames the file on disk and updates FilePath/FileName to match. Returns an
    // error message on failure (invalid name, collision, locked file) or null on success.
    public string? Rename(string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0)
            return "Filename cannot be empty.";

        if (!Path.HasExtension(newName))
            newName += Path.GetExtension(FilePath);

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "Filename contains invalid characters.";

        if (string.Equals(newName, FileName, StringComparison.Ordinal))
            return null;

        string dir = Path.GetDirectoryName(FilePath) ?? "";
        string newPath = Path.Combine(dir, newName);

        // On Windows the filesystem is case-insensitive, so a name that differs only by
        // case (e.g. "UPPER.JPG" -> "UPPER.jpg") refers to the SAME file, not a collision -
        // skip the existence check and go through a temporary intermediate name below,
        // since a direct File.Move between two paths that differ only by case is a no-op
        // on most filesystems and wouldn't actually update the stored casing.
        bool caseOnlyChange = string.Equals(newPath, FilePath, StringComparison.OrdinalIgnoreCase);

        if (!caseOnlyChange && File.Exists(newPath))
            return $"A file named \"{newName}\" already exists in this folder.";

        try
        {
            if (caseOnlyChange)
            {
                string tempPath = Path.Combine(dir, Guid.NewGuid().ToString("N") + Path.GetExtension(newPath));
                MoveWithRetry(FilePath, tempPath);
                MoveWithRetry(tempPath, newPath);
            }
            else
            {
                MoveWithRetry(FilePath, newPath);
            }
        }
        catch (Exception ex)
        {
            return $"Could not rename: {ex.Message}";
        }

        FilePath = newPath;
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(DisplayName));
        RefreshFileMetadata();
        return null;
    }

    // Mirrors the save-retry pattern elsewhere in this app: a rename can transiently
    // fail with IOException if antivirus/cloud-sync briefly holds the file right after
    // it was loaded or saved.
    private static void MoveWithRetry(string oldPath, string newPath)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(oldPath, newPath);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
