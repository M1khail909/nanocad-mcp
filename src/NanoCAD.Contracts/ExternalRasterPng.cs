using System.Buffers.Binary;
using System.Text;

namespace NanoCAD.Contracts;

public static class ExternalRasterPng
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint value = (uint)i;
        for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) != 0 ? 0xEDB88320U : 0U);
        return value;
    }).ToArray();

    private static DomainException Unavailable(string message) => new("CAPTURE_RASTER_PIXELS_UNAVAILABLE", message);
    private static void Read(Stream input, Span<byte> target, CancellationToken cancel)
    {
        while (!target.IsEmpty)
        {
            cancel.ThrowIfCancellationRequested();
            int count = input.Read(target);
            if (count == 0) throw Unavailable("The external PNG is truncated.");
            target = target[count..];
        }
    }
    private static uint Crc(uint value, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) value = CrcTable[(byte)(value ^ b)] ^ (value >> 8);
        return value;
    }
    private static bool ColorChunk(string type) => type is "sRGB" or "gAMA" or "cHRM";
    private static uint ChunkSize(Stream input, ReadOnlySpan<byte> header)
    {
        uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (size > int.MaxValue || input.Length - input.Position < (long)size + 4)
            throw Unavailable("The external PNG declares a chunk outside its file.");
        return size;
    }

    // Inspect the compressed file without allocating a chunk or decoding any pixels.
    // The DWG insertion, including its actual pixel dimensions, is the caller's authority.
    public static void Validate(Stream input, double width, double height, CancellationToken cancel)
    {
        if (!input.CanRead || !input.CanSeek) throw Unavailable("The external PNG must be a readable, seekable file.");
        try
        {
            input.Position = 0;
            Span<byte> header = stackalloc byte[8];
            Read(input, header, cancel);
            if (!header.SequenceEqual(Signature)) throw Unavailable("The placed file does not have the PNG signature.");
            long fileLength = input.Length;
            var buffer = new byte[32768];
            var unique = new HashSet<string>(StringComparer.Ordinal);
            bool headerSeen = false, dataSeen = false, dataEnded = false, hasData = false;
            byte colorType = 0;
            Span<byte> prefix = stackalloc byte[80]; // longest PNG text keyword and its NUL
            while (true)
            {
                Read(input, header, cancel);
                uint size = ChunkSize(input, header);
                foreach (byte b in header[4..])
                    if (b is not (>= 65 and <= 90 or >= 97 and <= 122)) throw Unavailable("The external PNG has an invalid chunk type.");
                string type = Encoding.ASCII.GetString(header[4..]);
                if (!headerSeen && type != "IHDR") throw Unavailable("The PNG must begin with its IHDR.");
                if ((type is "IHDR" or "PLTE" or "tRNS" || ColorChunk(type)) && !unique.Add(type))
                    throw Unavailable($"The external PNG repeats its {type} chunk.");
                if (type is "acTL" or "fcTL" or "fdAT" or "sTER" or "eXIf" or "iCCP" or "cICP" or "mDCV" or "cLLI")
                    throw Unavailable($"The external PNG uses {type} metadata whose presentation is outside this bitmap capture mode.");
                if (char.IsUpper(type[0]) && type is not ("IHDR" or "PLTE" or "IDAT" or "IEND"))
                    throw Unavailable($"The external PNG has an unsupported critical chunk {type}.");
                if (type == "IDAT" && dataEnded) throw Unavailable("PNG image-data chunks must be consecutive.");
                if (dataSeen && type != "IDAT") dataEnded = true;
                int keep = (int)Math.Min((uint)prefix.Length, size);
                uint crc = Crc(uint.MaxValue, header[4..]);
                Read(input, prefix[..keep], cancel);
                crc = Crc(crc, prefix[..keep]);
                for (long remaining = size - keep; remaining > 0;)
                {
                    int count = (int)Math.Min(remaining, buffer.Length);
                    Read(input, buffer.AsSpan(0, count), cancel);
                    crc = Crc(crc, buffer.AsSpan(0, count));
                    remaining -= count;
                }
                Read(input, header[..4], cancel);
                if (~crc != BinaryPrimitives.ReadUInt32BigEndian(header)) throw Unavailable($"The external PNG {type} checksum is invalid.");
                switch (type)
                {
                    case "IHDR":
                        if (size != 13) throw Unavailable("The PNG has an invalid IHDR length.");
                        uint x = BinaryPrimitives.ReadUInt32BigEndian(prefix);
                        uint y = BinaryPrimitives.ReadUInt32BigEndian(prefix[4..]);
                        colorType = prefix[9];
                        if (x is 0 or > int.MaxValue || y is 0 or > int.MaxValue || x != width || y != height)
                            throw Unavailable("The external PNG dimensions do not match the placed raster.");
                        if (prefix[8] != 8 || colorType is not (2 or 6) || prefix[10] != 0 || prefix[11] != 0 || prefix[12] > 1)
                            throw Unavailable("The external PNG must encode ordinary 8-bit RGB or RGBA samples.");
                        headerSeen = true;
                        break;
                    case "PLTE":
                        if (dataSeen || unique.Contains("tRNS") || size == 0 || size > 768 || size % 3 != 0)
                            throw Unavailable("The PNG has an invalid or misplaced suggested palette.");
                        break;
                    case "sRGB" or "gAMA" or "cHRM":
                        if (dataSeen || unique.Contains("PLTE") || type switch
                            {
                                "sRGB" => size != 1 || prefix[0] > 3,
                                "gAMA" => size != 4 || BinaryPrimitives.ReadUInt32BigEndian(prefix) is 0 or > int.MaxValue,
                                _ => size != 32
                            })
                            throw Unavailable($"The external PNG has an invalid or misplaced {type} chunk.");
                        break;
                    case "tRNS":
                        if (dataSeen || colorType != 2 || size != 6 || prefix[0] != 0 || prefix[2] != 0 || prefix[4] != 0)
                            throw Unavailable("The PNG has an invalid or misplaced 8-bit RGB transparency key.");
                        break;
                    case "tEXt" or "iTXt" or "zTXt":
                        int end = prefix[..keep].IndexOf((byte)0);
                        if (end < 1) throw Unavailable("The PNG has an invalid text keyword.");
                        string key = Encoding.Latin1.GetString(prefix[..end]);
                        if (key.Equals("XML:com.adobe.xmp", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Raw profile type ", StringComparison.OrdinalIgnoreCase))
                            throw Unavailable("The external PNG contains embedded profile or orientation metadata in a text chunk.");
                        break;
                    case "IDAT":
                        dataSeen = true;
                        hasData |= size != 0;
                        break;
                    case "IEND":
                        if (!hasData || size != 0 || input.Position != fileLength) throw Unavailable("The PNG has missing image data or an invalid end.");
                        return;
                }
            }
        }
        catch (IOException ex) { throw Unavailable("Cannot read the complete external PNG: " + ex.Message); }
        finally { input.Position = 0; }
    }

    private static void CopyBytes(Stream source, Stream destination, long length, byte[] buffer, CancellationToken cancel)
    {
        while (length > 0)
        {
            int count = (int)Math.Min(length, buffer.Length);
            Read(source, buffer.AsSpan(0, count), cancel);
            destination.Write(buffer, 0, count);
            length -= count;
        }
    }

    // original is the same open stream checked by Validate, and encoded is the
    // completed GDI+ scan-line transform. Never carry its synthesized color tags
    // into an untagged source or discard a source's explicit color interpretation.
    public static void PreserveColorMetadata(Stream original, Stream encoded, Stream output, CancellationToken cancel)
    {
        if (!original.CanSeek || !original.CanRead || !encoded.CanSeek || !encoded.CanRead || !output.CanWrite ||
            ReferenceEquals(original, output) || ReferenceEquals(encoded, output) || ReferenceEquals(original, encoded) ||
            (output.CanSeek && (output.Position != 0 || output.Length != 0)))
            throw Unavailable("Color-preserving PNG output needs two distinct seekable input files and a fresh output.");
        original.Position = encoded.Position = 0;
        try
        {
            var buffer = new byte[32768];
            Span<byte> header = stackalloc byte[8];
            Read(original, header, cancel);
            if (!header.SequenceEqual(Signature)) throw Unavailable("The original PNG signature changed.");
            using var color = new MemoryStream();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Read(original, header, cancel);
                uint size = ChunkSize(original, header);
                string type = Encoding.ASCII.GetString(header[4..]);
                if (type == "IDAT") break;
                if (type == "IEND") throw Unavailable("The original PNG has no image data.");
                if (ColorChunk(type))
                {
                    int expected = type == "sRGB" ? 1 : type == "gAMA" ? 4 : 32;
                    if (size != expected || !seen.Add(type)) throw Unavailable("The validated PNG color metadata changed.");
                    color.Write(header);
                    CopyBytes(original, color, size + 4L, buffer, cancel);
                }
                else original.Seek(size + 4L, SeekOrigin.Current);
            }
            Read(encoded, header, cancel);
            if (!header.SequenceEqual(Signature)) throw Unavailable("The encoded bitmap is not a PNG.");
            output.Write(header);
            bool first = true;
            while (true)
            {
                Read(encoded, header, cancel);
                uint size = ChunkSize(encoded, header);
                string type = Encoding.ASCII.GetString(header[4..]);
                if (first != (type == "IHDR") || (first && size != 13)) throw Unavailable("Invalid header in the encoded PNG.");
                if (ColorChunk(type)) encoded.Seek(size + 4L, SeekOrigin.Current);
                else
                {
                    output.Write(header);
                    CopyBytes(encoded, output, size + 4L, buffer, cancel);
                    if (first) { color.WriteTo(output); first = false; }
                }
                if (type == "IEND")
                {
                    if (size != 0 || encoded.Position != encoded.Length) throw Unavailable("Invalid end of the encoded PNG.");
                    return;
                }
            }
        }
        catch (IOException ex) { throw Unavailable("Cannot preserve the external PNG color metadata: " + ex.Message); }
        finally { original.Position = encoded.Position = 0; }
    }
}
