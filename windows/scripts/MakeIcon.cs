using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

// Builds the IntelByte icon from the plain white mark (transparent PNG, no backing disc):
//  * one hand-rendered frame per size (16..256) so the tray/taskbar icon stays crisp instead of a downscaled blob
//  * a thin soft dark outline so the white mark is still readable on light backgrounds (Explorer, light taskbar)
//  * frames < 256 are classic 32-bit DIBs (what System.Drawing.Icon and the shell load everywhere), 256 is PNG
internal static class MakeIcon
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };

    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: MakeIcon.exe <source.png> <out.ico> <out-hires.png>");
            return 1;
        }
        using (var src = new Bitmap(args[0]))
        {
            var box = AlphaBounds(src);
            var frames = new List<KeyValuePair<int, byte[]>>();
            foreach (var s in Sizes)
            {
                using (var bmp = Render(src, box, s))
                    frames.Add(new KeyValuePair<int, byte[]>(s, s >= 256 ? Png(bmp) : Dib(bmp)));
            }
            WriteIco(args[1], frames);
            using (var hi = Render(src, box, 512)) hi.Save(args[2], ImageFormat.Png);
        }
        Console.WriteLine("Wrote " + args[1] + " (" + Sizes.Length + " sizes) and " + args[2]);
        return 0;
    }

    private static Rectangle AlphaBounds(Bitmap b)
    {
        int minX = b.Width, minY = b.Height, maxX = -1, maxY = -1;
        for (var y = 0; y < b.Height; y++)
            for (var x = 0; x < b.Width; x++)
                if (b.GetPixel(x, y).A > 8)
                {
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
        if (maxX < 0) return new Rectangle(0, 0, b.Width, b.Height);
        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    private static Bitmap Render(Bitmap src, Rectangle box, int size)
    {
        // outline radius in px, and the padding that leaves room for it
        // Tray sizes (16-24) live on the taskbar, which is dark: no outline there, the mark gets every pixel.
        var ring = size <= 24 ? 0 : (size <= 64 ? 2 : Math.Max(2, size / 48));
        var pad = ring + (size <= 24 ? 0 : (int)Math.Round(size * 0.04));
        var avail = size - pad * 2;
        var scale = Math.Min((double)avail / box.Width, (double)avail / box.Height);
        var w = (int)Math.Round(box.Width * scale);
        var h = (int)Math.Round(box.Height * scale);
        var dest = new Rectangle((size - w) / 2, (size - h) / 2, w, h);

        var mark = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(mark))
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.DrawImage(src, dest, box, GraphicsUnit.Pixel);
        }

        var a = Alpha(mark);
        if (size <= 24)
        {
            // tray sizes: snap the soft edge to near-binary so the thin hat brim and the chin notch survive
            for (var i = 0; i < a.Length; i++) a[i] = (byte)Math.Max(0, Math.Min(255, (a[i] - 45) * 255 / 140));
        }
        else if (size <= 32)
        {
            // small sizes: firm up the anti-aliased edge so the silhouette doesn't turn into a soft blob
            for (var i = 0; i < a.Length; i++) a[i] = (byte)Math.Min(255, a[i] * 1.35);
        }
        var halo = Dilate(a, size, ring);

        var outBmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var px = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            // dark outline (premultiplied blend: white mark over the outline)
            var oa = halo[i] * 0.78 / 255.0;           // outline opacity
            var ma = a[i] / 255.0;                      // mark opacity
            var outA = ma + oa * (1 - ma);
            double r = 0, gr = 0, bl = 0;
            if (outA > 0)
            {
                r = (255 * ma + 12 * oa * (1 - ma)) / outA;
                gr = (255 * ma + 12 * oa * (1 - ma)) / outA;
                bl = (255 * ma + 16 * oa * (1 - ma)) / outA;
            }
            px[i * 4 + 0] = (byte)Math.Round(bl);
            px[i * 4 + 1] = (byte)Math.Round(gr);
            px[i * 4 + 2] = (byte)Math.Round(r);
            px[i * 4 + 3] = (byte)Math.Round(outA * 255);
        }
        var data = outBmp.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(px, 0, data.Scan0, px.Length);
        outBmp.UnlockBits(data);
        mark.Dispose();
        return outBmp;
    }

    private static byte[] Alpha(Bitmap b)
    {
        var n = b.Width * b.Height;
        var data = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var raw = new byte[n * 4];
        Marshal.Copy(data.Scan0, raw, 0, raw.Length);
        b.UnlockBits(data);
        var a = new byte[n];
        for (var i = 0; i < n; i++) a[i] = raw[i * 4 + 3];
        return a;
    }

    // max-filter over a disc of radius r (soft edge kept from the source alpha)
    private static byte[] Dilate(byte[] a, int size, int r)
    {
        var o = new byte[a.Length];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                byte m = 0;
                for (var dy = -r; dy <= r; dy++)
                    for (var dx = -r; dx <= r; dx++)
                    {
                        if (dx * dx + dy * dy > r * r + r) continue;
                        int xx = x + dx, yy = y + dy;
                        if (xx < 0 || yy < 0 || xx >= size || yy >= size) continue;
                        var v = a[yy * size + xx];
                        if (v > m) m = v;
                    }
                o[y * size + x] = m;
            }
        return o;
    }

    private static byte[] Png(Bitmap b)
    {
        using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); return ms.ToArray(); }
    }

    // classic ICO frame: BITMAPINFOHEADER (height doubled) + bottom-up BGRA + 1-bpp AND mask
    private static byte[] Dib(Bitmap b)
    {
        int w = b.Width, h = b.Height;
        var data = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var raw = new byte[w * h * 4];
        Marshal.Copy(data.Scan0, raw, 0, raw.Length);
        b.UnlockBits(data);
        var maskStride = ((w + 31) / 32) * 4;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(40); bw.Write(w); bw.Write(h * 2); bw.Write((short)1); bw.Write((short)32);
            bw.Write(0); bw.Write(w * h * 4 + maskStride * h); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            for (var y = h - 1; y >= 0; y--) bw.Write(raw, y * w * 4, w * 4);
            for (var y = h - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (var x = 0; x < w; x++)
                    if (raw[(y * w + x) * 4 + 3] == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                bw.Write(row);
            }
            return ms.ToArray();
        }
    }

    private static void WriteIco(string path, List<KeyValuePair<int, byte[]>> frames)
    {
        using (var fs = File.Create(path))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((short)0); bw.Write((short)1); bw.Write((short)frames.Count);
            var offset = 6 + 16 * frames.Count;
            foreach (var f in frames)
            {
                var s = f.Key >= 256 ? 0 : f.Key;
                bw.Write((byte)s); bw.Write((byte)s); bw.Write((byte)0); bw.Write((byte)0);
                bw.Write((short)1); bw.Write((short)32); bw.Write(f.Value.Length); bw.Write(offset);
                offset += f.Value.Length;
            }
            foreach (var f in frames) bw.Write(f.Value);
        }
    }
}
