using System.Security.Cryptography;
using SkiaSharp;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>
/// An uploaded picture, decoded and written again. Nothing of the original file is kept: no hidden data, no place where a photo was
/// taken, and nothing that a browser could take for something else than a picture.
/// </summary>
public sealed record MapImage(byte[] Content, int Width, int Height)
{
    public const int MaxBytes = 15 * 1024 * 1024;
    private const long MaxPixels = 50_000_000;
    private const int MaxSide = 4096;

    public string Hash => Convert.ToHexStringLower(SHA256.HashData(Content))[..16];

    /// <summary>Null, with the reason, when it isn't a picture that Nexus takes.</summary>
    public static MapImage? Read(byte[] file, out string problem)
    {
        problem = "This is not a PNG, JPEG or WebP picture.";
        using var data = SKData.CreateCopy(file);
        using var codec = SKCodec.Create(data);
        if (codec?.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            return null;

        // Known before decoding: a small file can hold a picture that takes all memory.
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if ((long)width * height > MaxPixels)
        {
            problem = $"This picture has {width} × {height} pixels. Make it smaller, to at most 50 million in all.";
            return null;
        }
        problem = "This picture is damaged.";
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null)
            return null;

        // Cameras store how they were held next to the picture. Turn it here, because that is not kept.
        var turn = codec.EncodedOrigin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        if (turn.ScaleX == 0)
            (width, height) = (height, width);
        var scale = Math.Min(1f, (float)MaxSide / Math.Max(width, height));
        (width, height) = (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));

        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        using var picture = SKImage.FromBitmap(bitmap);
        surface.Canvas.Clear(SKColors.White); // black lines on nothing can't be seen on a dark page
        surface.Canvas.Scale(scale);
        surface.Canvas.Concat(turn);
        surface.Canvas.DrawImage(picture, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var result = surface.Snapshot();
        using var encoded = result.Encode(SKEncodedImageFormat.Webp, 90);
        return new(encoded.ToArray(), width, height);
    }
}
