using System;
using System.IO;

namespace VideoSorter.Media;

// Implements spec §4.3: Pure helper for hover scrub preview frame index calculation and file loading without holding file handles
public static class HoverScrubHelper
{
    // Implements spec §4.3: Calculates zero-indexed frame position from horizontal mouse coordinate X across container width
    public static int CalculateFrameIndex(double positionX, double actualWidth, int frameCount)
    {
        if (frameCount <= 0 || actualWidth <= 0) return 0;
        double normX = Math.Clamp(positionX / actualWidth, 0.0, 1.0);
        int index = (int)(normX * frameCount);
        if (index >= frameCount) index = frameCount - 1;
        return index;
    }

    // Implements spec §4.3: Reads frame bytes from disk using File.ReadAllBytes without keeping open file streams
    public static byte[]? LoadFrameBytes(string frameFilePath)
    {
        if (string.IsNullOrEmpty(frameFilePath) || !File.Exists(frameFilePath)) return null;
        try
        {
            return File.ReadAllBytes(frameFilePath);
        }
        catch
        {
            return null;
        }
    }
}
