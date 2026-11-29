using System.Buffers;
using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace PilixSpan;

internal static class ScreenStream
{
    private const int MaxEdge = 1920;
    private const int MaxPixels = 1920 * 1080;
    private const int MaxPayload = 9 * 1024 * 1024;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(12);

    internal static async Task SendAsync(SessionWire wire, string display, ShareSettings settings, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            if (settings.Paused)
            {
                await wire.SendSignalAsync(SessionPacket.Paused, cancellation).ConfigureAwait(false);
                await Task.Delay(350, cancellation).ConfigureAwait(false);
                continue;
            }

            var quality = settings.Quality;
            using Bitmap frame = Capture(display, quality);
            if (!settings.Paused)
                await wire.SendFrameAsync(frame, cancellation).ConfigureAwait(false);
            await Task.Delay(quality.FrameDelay, cancellation).ConfigureAwait(false);
        }
    }

    private static Bitmap Capture(string display, CaptureQuality quality)
    {
        Screen screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == display)
            ?? throw new InvalidOperationException("The selected display was disconnected.");
        Rectangle bounds = screen.Bounds;
        double scale = Math.Min(1, Math.Min((double)quality.MaxEdge / Math.Max(bounds.Width, bounds.Height),
            Math.Sqrt((double)quality.MaxPixels / ((long)bounds.Width * bounds.Height))));
        int width = Math.Max(1, (int)(bounds.Width * scale));
        int height = Math.Max(1, (int)(bounds.Height * scale));
        var frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        try
        {
            using var drawing = Graphics.FromImage(frame);
            if (bounds.Size == frame.Size)
            {
                drawing.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            }
            else
            {
                using var source = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb);
                using (var capture = Graphics.FromImage(source))
                    capture.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);

                drawing.InterpolationMode = InterpolationMode.Bilinear;
                drawing.DrawImage(source, new Rectangle(Point.Empty, frame.Size));
            }

            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    internal static async Task SendFrameAsync(Stream channel, Bitmap frame, CancellationToken cancellation)
    {
        int width = frame.Width;
        int height = frame.Height;
        int rowBytes = width * 4;
        int size = rowBytes * height;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(size);
        using var packet = new MemoryStream();
        try
        {
            BitmapData data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppRgb);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * rowBytes, rowBytes);
            }
            finally
            {
                frame.UnlockBits(data);
            }

            packet.Position = 8;
            using (var compression = new ZLibStream(packet, CompressionLevel.Fastest, leaveOpen: true))
                compression.Write(pixels, 0, size);
        }
        finally
        {
            Array.Clear(pixels, 0, size);
            ArrayPool<byte>.Shared.Return(pixels);
        }

        byte[] buffer = packet.GetBuffer();
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(0, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(2, 2), (ushort)height);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(4, 4), checked((int)packet.Length - 8));
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(FrameTimeout);
            await channel.WriteAsync(buffer.AsMemory(0, (int)packet.Length), deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            Array.Clear(buffer, 0, (int)packet.Length);
        }
    }

    internal static async Task<Bitmap> ReadFrameAsync(Stream channel, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(FrameTimeout);
        byte[] header = new byte[8];
        await channel.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
        int width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
        int height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
        int size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
        if (width is <= 0 or > MaxEdge || height is <= 0 or > MaxEdge || width * height > MaxPixels ||
            size is <= 0 or > MaxPayload)
        {
            throw new InvalidDataException("The peer sent an invalid frame.");
        }

        int rowBytes = width * 4;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(rowBytes * height);
        byte[] payload = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            await channel.ReadExactlyAsync(payload.AsMemory(0, size), deadline.Token).ConfigureAwait(false);
            using var input = new MemoryStream(payload, 0, size, writable: false);
            using var decompression = new ZLibStream(input, CompressionMode.Decompress);
            decompression.ReadExactly(pixels.AsSpan(0, rowBytes * height));
            if (decompression.ReadByte() != -1)
                throw new InvalidDataException("The peer sent an oversized frame.");

            var frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            try
            {
                BitmapData data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppRgb);
                try
                {
                    for (int y = 0; y < height; y++)
                        Marshal.Copy(pixels, y * rowBytes, data.Scan0 + y * data.Stride, rowBytes);
                }
                finally
                {
                    frame.UnlockBits(data);
                }

                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }
        finally
        {
            Array.Clear(pixels, 0, rowBytes * height);
            Array.Clear(payload, 0, size);
            ArrayPool<byte>.Shared.Return(pixels);
            ArrayPool<byte>.Shared.Return(payload);
        }
    }
}

internal sealed record CaptureQuality(string Name, int MaxEdge, int MaxPixels, int FrameDelay)
{
    internal static readonly CaptureQuality[] Presets =
    [
        new("Data saver", 800, 800 * 450, 200),
        new("Balanced", 1280, 1280 * 720, 125),
        new("Detail", 1920, 1920 * 1080, 100)
    ];
    public override string ToString() => Name;
}

internal sealed class ShareSettings
{
    internal volatile CaptureQuality Quality = CaptureQuality.Presets[1];
    internal volatile bool Paused;
}
