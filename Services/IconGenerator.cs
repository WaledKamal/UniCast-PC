using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace UniCastPC.Services;

public enum TrayIconState
{
    Idle,
    Connecting,
    Connected
}

/// <summary>
/// Generates crisp state-coded System Tray icons at runtime (Idle / Connecting / Connected).
/// </summary>
public static class IconGenerator
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateTrayIcon(TrayIconState state)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color accent = state switch
            {
                TrayIconState.Connected => Color.FromArgb(255, 52, 211, 153),  // Emerald green
                TrayIconState.Connecting => Color.FromArgb(255, 251, 191, 36), // Amber
                _ => Color.FromArgb(255, 56, 189, 248)                         // Sky cyan
            };

            // Rounded tile
            using var path = CreateRoundedRect(new RectangleF(2, 2, 28, 28), 7);
            using var bg = new LinearGradientBrush(
                new PointF(0, 0), new PointF(size, size),
                Color.FromArgb(255, 22, 34, 58),
                Color.FromArgb(255, 11, 17, 30));
            g.FillPath(bg, path);

            using var border = new Pen(Color.FromArgb(170, accent), 1.4f);
            g.DrawPath(border, path);

            // TV frame
            using var screenPen = new Pen(Color.FromArgb(255, 234, 240, 248), 2.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(screenPen, new[]
            {
                new PointF(7f, 14f),
                new PointF(7f, 8.5f),
                new PointF(25f, 8.5f),
                new PointF(25f, 23f),
                new PointF(18f, 23f)
            });

            // Cast waves
            using var wavePen = new Pen(accent, 2.2f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            using var dotBrush = new SolidBrush(accent);
            g.FillEllipse(dotBrush, 6.2f, 20.4f, 3.2f, 3.2f);
            g.DrawArc(wavePen, 2.5f, 18.2f, 9.5f, 9.5f, 270, 90);
            g.DrawArc(wavePen, -1.2f, 14.5f, 17f, 17f, 270, 90);

            // Live status badge dot in top-right when active/connecting
            if (state != TrayIconState.Idle)
            {
                using var ring = new SolidBrush(Color.FromArgb(255, 11, 17, 30));
                g.FillEllipse(ring, 21f, 1f, 10f, 10f);
                g.FillEllipse(dotBrush, 22.5f, 2.5f, 7f, 7f);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
