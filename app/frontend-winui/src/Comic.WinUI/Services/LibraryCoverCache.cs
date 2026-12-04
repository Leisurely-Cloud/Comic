using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Comic.WinUI.Services.Native;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Comic.WinUI.Services;

internal sealed class LibraryCoverCache(ApplicationSettingsService settings, LibraryStorageService library) : IDisposable
{
    private const int ThumbnailEdge = 384;
    private const int MaxSourceBytes = 16 * 1024 * 1024;
    private const int MaxCachedFiles = 1024;
    private static readonly TimeSpan RemoteMaxAge = TimeSpan.FromDays(2);
    private readonly string _directory = Path.Combine(settings.SettingsDirectory, "cover-cache");
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly SemaphoreSlim _generationSlots = new(3);
    private int _writes;

    public async Task<string?> GetThumbnailAsync(string source, string fallback, CancellationToken cancellationToken)
    {
        var result = await TryGetAsync(source, cancellationToken);
        if (result is not null || string.Equals(source, fallback, StringComparison.OrdinalIgnoreCase)) return result;
        return await TryGetAsync(fallback, cancellationToken);
    }

    private async Task<string?> TryGetAsync(string source, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        string? cacheFile = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var local = Path.IsPathFullyQualified(source);
            Uri? uri = null;
            if (!local && (!Uri.TryCreate(source, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))) return null;

            string key;
            if (local)
            {
                var path = library.ResolveReaderImage(source);
                var info = new FileInfo(path);
                if (info.Length > MaxSourceBytes) return null;
                key = $"local\n{path}\n{info.Length}\n{info.LastWriteTimeUtc.Ticks}";
                source = path;
            }
            else key = $"remote\n{uri!.AbsoluteUri}";

            cacheFile = Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".png");
            if (IsCurrent(cacheFile, local)) return cacheFile;

            await _generationSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsCurrent(cacheFile, local)) return cacheFile;

                await using var input = local
                    ? new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true)
                    : await ReadRemoteAsync(uri!, cancellationToken).ConfigureAwait(false);
                if (input is null) return File.Exists(cacheFile) ? cacheFile : null;

                Directory.CreateDirectory(_directory);
                await GenerateAsync(input, cacheFile, cancellationToken).ConfigureAwait(false);
                if (Interlocked.Increment(ref _writes) % 32 == 1) Trim();
                return cacheFile;
            }
            finally { _generationSlots.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return File.Exists(cacheFile) ? cacheFile : null;
        }
    }

    private static bool IsCurrent(string file, bool local) =>
        File.Exists(file) && (local || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < RemoteMaxAge);

    private async Task<Stream?> ReadRemoteAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_http.Timeout);
        var token = deadline.Token;
        using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxSourceBytes) return null;
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var copy = new MemoryStream();
        try
        {
            var buffer = new byte[65536];
            int read;
            while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + read > MaxSourceBytes)
                {
                    copy.Dispose();
                    return null;
                }
                copy.Write(buffer, 0, read);
            }

            copy.Position = 0;
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    private static async Task GenerateAsync(Stream input, string destination, CancellationToken cancellationToken)
    {
        using var image = input.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(image).AsTask(cancellationToken).ConfigureAwait(false);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            (ulong)decoder.PixelWidth * decoder.PixelHeight > 100_000_000)
            throw new InvalidDataException("封面尺寸超出缩略图解码范围。");

        var ratio = Math.Min(1, (double)ThumbnailEdge / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * ratio)),
            ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * ratio)),
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
            .AsTask(cancellationToken).ConfigureAwait(false);

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using IRandomAccessStream stream = output.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream)
                    .AsTask(cancellationToken).ConfigureAwait(false);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void Trim()
    {
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.png")
                .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxCachedFiles))
            {
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}
