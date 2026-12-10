using System;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace VideoSorter.App.Services;

/// <summary>
/// Generates compact, high-visibility drag visual bitmaps for video drag-and-drop operations.
/// Prevents large thumbnail overlays from obscuring drop targets like folder lists.
/// </summary>
public static class DragVisualHelper
{
    private const int Width = 48;
    private const int Height = 48;

    /// <summary>
    /// Creates a compact, crisp 48x48 icon badge representing the dragged video(s).
    /// </summary>
    /// <param name="itemCount">Number of video items being dragged.</param>
    /// <returns>A SoftwareBitmap ready for DragUI.SetContentFromSoftwareBitmap.</returns>
    public static SoftwareBitmap CreateDragIconBitmap(int itemCount = 1)
    {
        // BGRA8 premultiplied pixel buffer (4 bytes per pixel)
        byte[] pixels = new byte[Width * Height * 4];

        // Draw shadow / glow behind the card (radius 5 to 43)
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                // Rounded rectangle for the main card: bounds [4..43, 4..43], corner radius 6
                int left = 4, top = 4, right = 43, bottom = 43, radius = 6;
                float dist = ComputeSignedDistanceRoundedRect(x, y, left, top, right, bottom, radius);

                if (dist < -2.0f)
                {
                    // Card interior fill: dark modern slate #1C1C22, alpha 235
                    SetPixel(pixels, x, y, 28, 28, 34, 235);
                }
                else if (dist <= 0.0f)
                {
                    // Card border: 2px accent cyan/blue #0078D7
                    SetPixel(pixels, x, y, 0, 120, 215, 255);
                }
                else if (dist < 3.0f)
                {
                    // Outer subtle shadow
                    float shadowAlpha = (1.0f - (dist / 3.0f)) * 80f;
                    SetPixel(pixels, x, y, 0, 0, 0, (byte)shadowAlpha);
                }
            }
        }

        // Draw video camera icon inside the card:
        // Camera body: [14..29, 18..30] with rounded corners
        for (int y = 18; y <= 30; y++)
        {
            for (int x = 14; x <= 29; x++)
            {
                // 1px corner radius on camera body
                if ((x == 14 && (y == 18 || y == 30)) || (x == 29 && (y == 18 || y == 30)))
                    continue;
                SetPixel(pixels, x, y, 255, 255, 255, 255);
            }
        }

        // Camera lens triangle / trapezoid: X from 31 to 35, tapering into body
        // y range at x=31: 21..27; at x=35: 18..30
        for (int x = 31; x <= 35; x++)
        {
            float t = (x - 31) / 4.0f;
            int minY = (int)Math.Round(22 - (t * 4.0f));
            int maxY = (int)Math.Round(26 + (t * 4.0f));
            for (int y = minY; y <= maxY; y++)
            {
                SetPixel(pixels, x, y, 255, 255, 255, 255);
            }
        }

        // Play triangle inside camera body: punch dark play triangle in white camera
        // Center around x=20..24, y=21..27
        for (int x = 20; x <= 24; x++)
        {
            int halfH = (x - 20);
            int minY = 24 - halfH;
            int maxY = 24 + halfH;
            for (int y = minY; y <= maxY; y++)
            {
                SetPixel(pixels, x, y, 28, 28, 34, 255);
            }
        }

        // If multiple items are selected (itemCount > 1), draw a multi-item badge in top-right corner
        if (itemCount > 1)
        {
            // Badge circle at center (36, 11), radius 8
            int cx = 36, cy = 11, r = 8;
            for (int y = cy - r - 1; y <= cy + r + 1; y++)
            {
                for (int x = cx - r - 1; x <= cx + r + 1; x++)
                {
                    if (x < 0 || x >= Width || y < 0 || y >= Height) continue;
                    float d = (float)Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    if (d <= r - 1)
                    {
                        // Badge fill: accent red/orange #E81123 or vibrant accent #FF4081
                        SetPixel(pixels, x, y, 232, 17, 35, 255);
                    }
                    else if (d <= r)
                    {
                        // Badge border: white 1px
                        SetPixel(pixels, x, y, 255, 255, 255, 255);
                    }
                }
            }

            // Draw a small "+" symbol or mini badge indicator inside circle
            // Horizontal bar: [33..39, 11]
            for (int x = cx - 3; x <= cx + 3; x++)
            {
                SetPixel(pixels, x, cy, 255, 255, 255, 255);
            }
            // Vertical bar: [36, 8..14]
            for (int y = cy - 3; y <= cy + 3; y++)
            {
                SetPixel(pixels, cx, y, 255, 255, 255, 255);
            }
        }

        var buffer = pixels.AsBuffer();
        var softwareBitmap = SoftwareBitmap.CreateCopyFromBuffer(
            buffer,
            BitmapPixelFormat.Bgra8,
            Width,
            Height,
            BitmapAlphaMode.Premultiplied);

        return softwareBitmap;
    }

    private static float ComputeSignedDistanceRoundedRect(int x, int y, int left, int top, int right, int bottom, int radius)
    {
        float cx = (left + right) / 2.0f;
        float cy = (top + bottom) / 2.0f;
        float halfW = (right - left) / 2.0f;
        float halfH = (bottom - top) / 2.0f;

        float dx = Math.Abs(x + 0.5f - cx) - (halfW - radius);
        float dy = Math.Abs(y + 0.5f - cy) - (halfH - radius);

        float outsideX = Math.Max(dx, 0.0f);
        float outsideY = Math.Max(dy, 0.0f);
        float distOutside = (float)Math.Sqrt(outsideX * outsideX + outsideY * outsideY);
        float distInside = Math.Min(Math.Max(dx, dy), 0.0f);

        return (distOutside + distInside) - radius;
    }

    private static void SetPixel(byte[] pixels, int x, int y, byte r, byte g, byte b, byte a)
    {
        if (x < 0 || x >= Width || y < 0 || y >= Height) return;
        int idx = (y * Width + x) * 4;

        // Premultiply RGB with Alpha for Premultiplied BGRA8
        float alphaNorm = a / 255.0f;
        pixels[idx + 0] = (byte)(b * alphaNorm); // Blue
        pixels[idx + 1] = (byte)(g * alphaNorm); // Green
        pixels[idx + 2] = (byte)(r * alphaNorm); // Red
        pixels[idx + 3] = a;                     // Alpha
    }
}
