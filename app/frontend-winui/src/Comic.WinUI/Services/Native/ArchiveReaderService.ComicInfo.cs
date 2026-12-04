using System.Xml;
using System.Xml.Linq;

namespace Comic.WinUI.Services.Native;

public sealed partial class ArchiveReaderService
{
    private const int MaxComicInfoBytes = 256 * 1024;

    private sealed record ArchiveComicInfo(string? Series, string? Title);

    private static ArchiveComicInfo? ReadComicInfo(ArchiveReadCache cache, Stream file, int index,
        ArchiveEntryMetadata metadata, CancellationToken cancellationToken)
    {
        if (metadata.Encrypted) return null;

        try
        {
            byte[] bytes;
            // Scan owns the cache at this point. No image token or shared session has been published.
            using (var lease = cache.AcquireAsync(cancellationToken).GetAwaiter().GetResult())
            {
                var entry = lease.Entries[index];
                if (entry.Length is <= 0 or > MaxComicInfoBytes ||
                    entry.CompressedLength is <= 0 or > 2 * MaxComicInfoBytes) return null;

                lease.Attach(file);
                using var source = entry.Open();
                bytes = new byte[(int)entry.Length];
                var offset = 0;
                while (offset < bytes.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = source.Read(bytes, offset, Math.Min(8192, bytes.Length - offset));
                    if (read == 0) return null;
                    offset += read;
                }
                if (source.ReadByte() != -1) return null;
            }

            if (ComputeCrc32(bytes, cancellationToken) != metadata.Crc32) return null;
            using var content = new MemoryStream(bytes, writable: false);
            using var xml = XmlReader.Create(content, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxComicInfoBytes,
            });
            var root = XDocument.Load(xml).Root;
            cancellationToken.ThrowIfCancellationRequested();
            if (root?.Name.LocalName != "ComicInfo") return null;
            return new(ReadLabel(root, "Series"), ReadLabel(root, "Title"));
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException or NotSupportedException)
        {
            // Reading the images remains possible when optional metadata is broken.
            return null;
        }
    }

    private static string? ReadLabel(XElement root, string name)
    {
        var field = root.Elements().FirstOrDefault(element => element.Name.LocalName == name && !element.HasElements);
        if (field is null) return null;
        var text = string.Join(' ', field.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length is > 0 and <= 512 ? text : null;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes, CancellationToken cancellationToken)
    {
        var crc = uint.MaxValue;
        for (var index = 0; index < bytes.Length; index++)
        {
            if ((index & 0xffff) == 0) cancellationToken.ThrowIfCancellationRequested();
            crc = CrcTable[(crc ^ bytes[index]) & 0xff] ^ (crc >> 8);
        }
        return crc ^ uint.MaxValue;
    }
}
