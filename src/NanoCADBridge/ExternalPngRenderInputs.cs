using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Teigha.DatabaseServices;

namespace NanoCADBridge;

// The assessed OpenGL bitmap vectorizer draws external PNG scan lines in reverse
// order. Normalize its texture input, before native clipping, stacking and camera
// projection. Only the disposable side database sees the render definitions.
internal sealed class ExternalPngRenderInputs : IDisposable
{
    const string BitmapModuleHash = "59A05275457590F5EBBF605CC6704B7BAB4D3A9705D6D3EBF6B7877CCBD30D00";
    const string DatabaseModuleHash = "A4DEDB95071846C51BA1A17D7C04CDA05E8A96D49B6D7A36D1A08FB977D52E9B";
    static readonly Lazy<bool> KnownBitmapModule = new(() =>
    {
        var file = Path.Combine(Path.GetDirectoryName(typeof(Database).Assembly.Location)!, "WinOpenGL_cc.txv");
        static string Digest(string path)
        {
            using var stream = File.OpenRead(path);
            using var hash = SHA256.Create();
            return Convert.ToHexString(hash.ComputeHash(stream));
        }
        return Digest(file) == BitmapModuleHash && Digest(typeof(Database).Assembly.Location) == DatabaseModuleHash;
    });
    readonly List<string> files = new();
    sealed record Texture(string Path, string Sha256, int Width, int Height)
    {
        internal int Occurrences { get; set; }
    }
    readonly Dictionary<string, Texture> textures = new(StringComparer.OrdinalIgnoreCase);
    readonly List<object> resources = new();
    int occurrences, definitions;
    internal object Evidence
    {
        get
        {
            var inventory = textures.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair =>
                new { file = pair.Key.ToUpperInvariant(), pair.Value.Sha256, pair.Value.Width, pair.Value.Height, pair.Value.Occurrences });
            var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inventory));
            return new
            {
                definitions,
                occurrences,
                resource_sample = resources,
                sample_truncated = resources.Count < definitions,
                input_set_sha256 = Convert.ToHexString(fingerprint),
                pixel_basis = "external_file_at_render_time",
                scanline_adapter = "winopengl_external_png",
                referenced_dwg_contents = "not_traversed"
            };
        }
    }

    static DomainException Unavailable(string detail) => new("CAPTURE_RASTER_PIXELS_UNAVAILABLE", detail);
    internal static void CheckClip(RasterImage image)
    {
        if ((image.DisplayOptions & ImageDisplayOptions.Clip) == 0 || image.ClipBoundaryType != ClipBoundaryType.Poly) return;
        using var ring = image.GetClipBoundary();
        if (!CadRasterImageClip391.Closed(ring))
            throw Unavailable($"Raster {image.Handle} has an open native clip polygon. Inspect placement.clip_editing.boundary_world and reapply set_raster_image_clip with the intended corners. Ordinary drawing capture remains available.");
    }
    internal static void CheckRenderer(bool moduleSelected)
    {
        if (!moduleSelected || !KnownBitmapModule.Value)
            throw Unavailable("The external PNG scan-line convention has not been verified for this bitmap renderer.");
    }

    Texture Prepare(DrawingReferenceStatus.Resource resource, CancellationToken cancel)
    {
        var path = Path.GetFullPath(resource.Active!);
        if (textures.TryGetValue(path, out var existing))
        {
            if (resource.Width != existing.Width || resource.Height != existing.Height)
                throw Unavailable("Shared raster definitions disagree on the external PNG dimensions.");
            return existing;
        }
        if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw Unavailable("The placed raster is outside the external PNG capture mode.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ExternalRasterPng.Validate(input, resource.Width, resource.Height, cancel);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int bytes;
        while ((bytes = input.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, bytes);
        }
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        input.Position = 0;
        using var original = System.Drawing.Image.FromStream(input, false, true);
        if (original.RawFormat.Guid != ImageFormat.Png.Guid || original is not Bitmap bitmap ||
            bitmap.Width != resource.Width || bitmap.Height != resource.Height ||
            bitmap.PixelFormat is not (PixelFormat.Format24bppRgb or PixelFormat.Format32bppArgb) ||
            bitmap.PropertyIdList.Contains(0x0112) || bitmap.PropertyIdList.Contains(0x8773))
            throw Unavailable("The linked file must match the placed raster dimensions and decode as a true-color PNG with ordinary pixel orientation.");
        cancel.ThrowIfCancellationRequested();
        var directory = LocalSecurity.SecureDirectory(Path.Combine(Discovery.Root, "drawing-inputs"));
        string result = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".png");
        using var encoded = new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".encoding"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        bitmap.RotateFlip(RotateFlipType.RotateNoneFlipY);
        bitmap.Save(encoded, ImageFormat.Png);
        cancel.ThrowIfCancellationRequested();
        using (var output = new FileStream(result, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            files.Add(result);
            ExternalRasterPng.PreserveColorMetadata(input, encoded, output, cancel);
        }
        var texture = new Texture(result, digest, bitmap.Width, bitmap.Height);
        textures.Add(path, texture);
        return texture;
    }

    internal void Draw(Database side, Transaction tx, DrawingReferenceStatus.Inventory inventory, Action update, CancellationToken cancel)
    {
        var originalBindings = new List<(RasterImage Image, ObjectId Definition)>();
        try
        {
            foreach (var group in inventory.Items.Where(p => p.Value.Kind == "raster").GroupBy(p => p.Value.Definition))
            {
                cancel.ThrowIfCancellationRequested();
                var first = group.First().Value;
                Texture texture = Prepare(first, cancel);
                definitions++;
                if (resources.Count < 8)
                    resources.Add(new
                    {
                        definition = first.Definition.Handle.ToString(),
                        source_file = first.Active,
                        sha256 = texture.Sha256,
                        width = texture.Width,
                        height = texture.Height
                    });
                var dictionaryId = RasterImageDef.CreateImageDictionary(side);
                var dict = (DBDictionary)tx.GetObject(dictionaryId, OpenMode.ForWrite);
                using var renderDef = new RasterImageDef();
                var renderId = dict.SetAt(Guid.NewGuid().ToString("N"), renderDef);
                tx.AddNewlyCreatedDBObject(renderDef, true);
                renderDef.SourceFileName = texture.Path;
                renderDef.Load();
                if (!renderDef.IsLoaded || renderDef.Size.X != first.Width || renderDef.Size.Y != first.Height)
                    throw Unavailable("The native bitmap loader did not retain the normalized image dimensions.");
                foreach (var member in group)
                {
                    cancel.ThrowIfCancellationRequested();
                    var image = (RasterImage)tx.GetObject(member.Key, OpenMode.ForWrite);
                    if (image.Database != side || image.ImageDefId != group.Key) throw Unavailable("A detached raster binding changed.");
                    originalBindings.Add((image, group.Key));
                    image.ImageDefId = renderId;
                    if (image.ImageDefId != renderId) throw Unavailable("The detached raster did not bind its texture.");
                    occurrences++;
                    texture.Occurrences++;
                }
            }
            cancel.ThrowIfCancellationRequested();
            update();
        }
        finally
        {
            foreach (var (image, original) in originalBindings)
                image.ImageDefId = original;
        }
    }

    public void Dispose()
    {
        foreach (var path in files) File.Delete(path);
    }
}
