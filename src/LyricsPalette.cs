using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace DiffuseWindows
{
    internal static class LyricsPalette
    {
        /// <summary>
        /// Picks the album art's dominant vivid hue and turns it into a light tint, so text
        /// follows the artwork while staying readable over the blurred wallpaper.
        /// </summary>
        public static Color LightPaletteColor(Bitmap source)
        {
            if (source == null || source.Width <= 0 || source.Height <= 0) return Color.White;
            try
            {
                using (var sample = new Bitmap(24, 24))
                {
                    using (Graphics g = Graphics.FromImage(sample))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(source, 0, 0, 24, 24);
                    }

                    double sumX = 0, sumY = 0, sumSat = 0, totalWeight = 0;
                    for (int y = 0; y < sample.Height; y++)
                    {
                        for (int x = 0; x < sample.Width; x++)
                        {
                            Color c = sample.GetPixel(x, y);
                            double h, s, v;
                            RgbToHsv(c, out h, out s, out v);
                            if (v < 0.2) continue;
                            double weight = s * v;
                            weight *= weight;
                            if (weight <= 0) continue;
                            double angle = h * Math.PI / 180.0;
                            sumX += Math.Cos(angle) * weight;
                            sumY += Math.Sin(angle) * weight;
                            sumSat += s * weight;
                            totalWeight += weight;
                        }
                    }
                    if (totalWeight < 0.5) return Color.White;
                    double hue = (Math.Atan2(sumY, sumX) * 180.0 / Math.PI + 360.0) % 360.0;
                    double saturation = sumSat / totalWeight;
                    return HsvToColor(hue, Math.Max(0.12, Math.Min(0.42, saturation * 0.5)), 1.0);
                }
            }
            catch
            {
                return Color.White;
            }
        }

        private static void RgbToHsv(Color c, out double h, out double s, out double v)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double d = max - min;
            v = max;
            s = max <= 0 ? 0 : d / max;
            if (d <= 0) h = 0;
            else if (max == r) h = 60.0 * (((g - b) / d) % 6.0);
            else if (max == g) h = 60.0 * ((b - r) / d + 2.0);
            else h = 60.0 * ((r - g) / d + 4.0);
            if (h < 0) h += 360.0;
        }

        private static Color HsvToColor(double h, double s, double v)
        {
            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            double m = v - c;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromArgb(
                (int)Math.Round((r + m) * 255),
                (int)Math.Round((g + m) * 255),
                (int)Math.Round((b + m) * 255));
        }
    }
}
