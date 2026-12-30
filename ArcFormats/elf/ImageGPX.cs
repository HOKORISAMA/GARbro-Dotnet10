//! \file       ImageGPX.cs
//! \brief      elf AIWEngine indexed image format.
//

using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameRes.Formats.Elf
{
    internal class GpxMetaData : ImageMetaData
    {
        public int  Mode;
    }

    [Export(typeof(ImageFormat))]
    public class GpxFormat : ImageFormat
    {
        public override string         Tag { get { return "GPX"; } }
        public override string Description { get { return "AIWEngine indexed image format"; } }
        public override uint     Signature { get { return 0; } }
        public override bool      CanWrite { get { return true; } }

        const int HeaderSize = 10;
        const int PaletteColors = 236;  // palette entries 10..245
        const int PaletteStart  = 10;

        public override ImageMetaData ReadMetaData (IBinaryStream file)
        {
            if (!file.Name.HasExtension (".gpx") || file.Length <= HeaderSize + PaletteColors*3)
                return null;
            int x = file.ReadUInt16();
            int y = file.ReadUInt16();
            int w = file.ReadUInt16();
            int h = file.ReadUInt16();
            int mode = file.ReadUInt16();
            if (0 == w || w > 0x1000 || 0 == h || h > 0x1000 || mode > 1)
                return null;
            return new GpxMetaData {
                Width = (uint)w,
                Height = (uint)h,
                OffsetX = x,
                OffsetY = y,
                BPP = 8,
                Mode = mode,
            };
        }

        public override ImageData Read (IBinaryStream file, ImageMetaData info)
        {
            var meta = (GpxMetaData)info;
            file.Position = HeaderSize;
            var rgb = file.ReadBytes (PaletteColors*3);
            if (rgb.Length != PaletteColors*3)
                throw new InvalidFormatException();
            var colors = new Color[256];
            for (int i = 0; i < colors.Length; ++i)
                colors[i] = Colors.Black;
            for (int i = 0; i < PaletteColors; ++i)
                colors[PaletteStart+i] = Color.FromRgb (rgb[i*3], rgb[i*3+1], rgb[i*3+2]);

            using (var reader = new GpxReader (file.AsStream, (int)info.Width, (int)info.Height))
            {
                var pixels = reader.Unpack (meta.Mode);
                return ImageData.Create (info, PixelFormats.Indexed8, new BitmapPalette (colors),
                                         pixels, (int)info.Width);
            }
        }

        public override void Write (Stream file, ImageData image)
        {
            var bitmap = image.Bitmap;
            int width = (int)image.Width;
            int height = (int)image.Height;
            var pixels = new byte[width*height];
            var colors = new Color[256];
            for (int i = 0; i < colors.Length; ++i)
                colors[i] = Colors.Black;

            if (PixelFormats.Indexed8 == bitmap.Format)
            {
                // keep original indices and palette
                bitmap.CopyPixels (pixels, width, 0);
                var source = bitmap.Palette.Colors;
                for (int i = 0; i < source.Count && i < 256; ++i)
                    colors[i] = source[i];
                RemapUnfadedColors (pixels, colors);
            }
            else
            {
                // quantize into the slots that are both stored and faded: 10..15, 32..245
                var palette = new BitmapPalette (bitmap, 220);
                var converted = new FormatConvertedBitmap (bitmap, PixelFormats.Indexed8, palette, 0);
                converted.CopyPixels (pixels, width, 0);
                var slots = new byte[256];
                for (int i = 0; i < palette.Colors.Count && i < 220; ++i)
                {
                    int slot = i < 6 ? PaletteStart + i : 32 + i - 6;
                    slots[i] = (byte)slot;
                    colors[slot] = palette.Colors[i];
                }
                for (int i = 0; i < pixels.Length; ++i)
                    pixels[i] = slots[pixels[i]];
            }

            using (var output = new BinaryWriter (file, System.Text.Encoding.ASCII, true))
            {
                output.Write ((ushort)image.OffsetX);
                output.Write ((ushort)image.OffsetY);
                output.Write ((ushort)width);
                output.Write ((ushort)height);
                output.Write ((ushort)0); // row-major mode
                for (int i = PaletteStart; i < PaletteStart+PaletteColors; ++i)
                {
                    output.Write (colors[i].R);
                    output.Write (colors[i].G);
                    output.Write (colors[i].B);
                }
                output.Flush();
                new GpxWriter (file, pixels, width, height).Pack();
            }
        }

        /// <summary>
        /// Game's fade routine (sub_409590) skips palette entries 16..31, so move pixels that
        /// use them to the nearest color among 10..15 and 32..245.
        /// </summary>
        static void RemapUnfadedColors (byte[] pixels, Color[] colors)
        {
            var map = new byte[256];
            for (int i = 0; i < 256; ++i)
                map[i] = (byte)i;
            for (int i = 16; i < 32; ++i)
            {
                int best = int.MaxValue;
                for (int j = PaletteStart; j < PaletteStart+PaletteColors; ++j)
                {
                    if (j >= 16 && j < 32)
                        continue;
                    int r = colors[i].R - colors[j].R;
                    int g = colors[i].G - colors[j].G;
                    int b = colors[i].B - colors[j].B;
                    int distance = r*r + g*g + b*b;
                    if (distance < best)
                    {
                        best = distance;
                        map[i] = (byte)j;
                    }
                }
            }
            for (int i = 0; i < pixels.Length; ++i)
                pixels[i] = map[pixels[i]];
        }
    }

    internal static class GpxTables
    {
        public static readonly int[] RowNear    = { -1, -2, -4, -6, -8, -12, -16, -20 };
        public static readonly int[] RowFar     = { -20, -16, -12, -8, -6, -4, -2, -1, 0, 1, 2, 4, 6, 8, 12, 16 };
        public static readonly int[] ColumnNear = { 1, 2, 4, 6, 8, 12, 16, 20 };
        public static readonly int[] ColumnFar  = { 20, 16, 12, 8, 6, 4, 2, 1, 0, -1, -2, -4, -6, -8, -12, -16 };
    }

    internal sealed class GpxReader : MsbBitStream
    {
        int             m_width;
        int             m_height;
        byte[]          m_output;

        public GpxReader (Stream input, int width, int height)
            : base (input, true)
        {
            m_width = width;
            m_height = height;
            m_output = new byte[width*height];
        }

        public byte[] Unpack (int mode)
        {
            if (0 == mode)
                UnpackRows();
            else
                UnpackColumns();
            return m_output;
        }

        int ReadBits (int count)
        {
            int bits = GetBits (count);
            if (-1 == bits)
                throw new InvalidFormatException ("Unexpected end of GPX stream");
            return bits;
        }

        int GetLength ()
        {
            if (ReadBits (1) != 0) return ReadBits (1) + 2;
            if (ReadBits (1) != 0) return ReadBits (2) + 4;
            if (ReadBits (1) != 0) return ReadBits (3) + 8;
            if (ReadBits (1) != 0) return ReadBits (6) + 16;
            if (ReadBits (1) != 0) return ReadBits (8) + 80;
            return ReadBits (10) + 336;
        }

        int GetDistance ()
        {
            return ReadBits (1) != 0 ? ReadBits (1) + 2 : ReadBits (2) + 4;
        }

        void UnpackRows ()
        {
            for (int y = 0; y < m_height; ++y)
            {
                int row = y * m_width;
                for (int x = 0; x < m_width; )
                {
                    if (ReadBits (1) != 0)
                    {
                        m_output[row + x++] = (byte)ReadBits (8);
                        continue;
                    }
                    int src_x, src_y;
                    if (ReadBits (1) != 0)
                    {
                        if (ReadBits (1) != 0)
                        {
                            src_x = x + GpxTables.RowFar[ReadBits (4)];
                            src_y = y - 1;
                        }
                        else
                        {
                            src_x = x + GpxTables.RowNear[ReadBits (3)];
                            src_y = y;
                        }
                    }
                    else
                    {
                        src_y = y - GetDistance();
                        src_x = x + GpxTables.RowFar[ReadBits (4)];
                    }
                    for (int count = GetLength(); count > 0; --count, ++x, ++src_x)
                    {
                        if (x >= m_width)
                            continue;
                        int dst = row + x;
                        if (src_x >= 0 && src_x < m_width && src_y >= 0)
                            m_output[dst] = m_output[src_y * m_width + src_x];
                        else if (x > 0)
                            m_output[dst] = m_output[dst-1];
                        else if (y > 0)
                            m_output[dst] = m_output[dst-m_width];
                    }
                }
            }
        }

        void UnpackColumns ()
        {
            for (int x = 0; x < m_width; ++x)
            {
                for (int y = 0; y < m_height; )
                {
                    if (ReadBits (1) != 0)
                    {
                        m_output[y++ * m_width + x] = (byte)ReadBits (8);
                        continue;
                    }
                    int src_x, src_y;
                    if (ReadBits (1) == 0)
                    {
                        src_x = x - GetDistance();
                        src_y = y - GpxTables.ColumnFar[ReadBits (4)];
                    }
                    else if (ReadBits (1) != 0)
                    {
                        src_x = x - 1;
                        src_y = y - GpxTables.ColumnFar[ReadBits (4)];
                    }
                    else
                    {
                        src_x = x;
                        src_y = y - GpxTables.ColumnNear[ReadBits (3)];
                    }
                    for (int count = GetLength(); count > 0; --count, ++y, ++src_y)
                    {
                        if (y < m_height && src_x >= 0 && src_y >= 0 && src_y < m_height)
                            m_output[y * m_width + x] = m_output[src_y * m_width + src_x];
                    }
                }
            }
        }
    }

    /// <summary>Row-major (mode 0) compressor.</summary>
    internal class GpxWriter
    {
        const int MaxLength = 1359;

        Stream          m_output;
        byte[]          m_pixels;
        int             m_width;
        int             m_height;

        public GpxWriter (Stream output, byte[] pixels, int width, int height)
        {
            m_output = output;
            m_pixels = pixels;
            m_width = width;
            m_height = height;
        }

        public void Pack ()
        {
            var bits = new AiwBitWriter (m_output);
            for (int y = 0; y < m_height; ++y)
            {
                for (int x = 0; x < m_width; )
                {
                    int length = 1;     // matches shorter than 2 are not encodable
                    int distance = 0, index = 0;
                    bool near = false;
                    for (int i = 0; i < GpxTables.RowNear.Length; ++i)
                    {
                        int n = MatchLength (x, y, x + GpxTables.RowNear[i], y);
                        if (n > length)
                        {
                            length = n; distance = 0; index = i; near = true;
                        }
                    }
                    for (int dy = 1; dy < 8 && dy <= y; ++dy)
                    {
                        for (int i = 0; i < GpxTables.RowFar.Length; ++i)
                        {
                            int n = MatchLength (x, y, x + GpxTables.RowFar[i], y - dy);
                            if (n > length)
                            {
                                length = n; distance = dy; index = i; near = false;
                            }
                        }
                    }
                    if (length < 2)
                    {
                        bits.Write (1, 1);
                        bits.Write (m_pixels[y * m_width + x++], 8);
                        continue;
                    }
                    if (near)
                    {
                        bits.Write (2, 3);              // 0 1 0
                        bits.Write (index, 3);
                    }
                    else if (1 == distance)
                    {
                        bits.Write (3, 3);              // 0 1 1
                        bits.Write (index, 4);
                    }
                    else
                    {
                        bits.Write (0, 2);              // 0 0
                        if (distance < 4)
                            bits.Write (distance, 2);   // 1x
                        else
                            bits.Write (distance - 4, 3); // 0xx
                        bits.Write (index, 4);
                    }
                    WriteLength (bits, length);
                    x += length;
                }
            }
            bits.Flush();
        }

        int MatchLength (int x, int y, int src_x, int src_y)
        {
            if (src_x < 0 || src_x >= m_width)
                return 0;
            int dst = y * m_width + x;
            int src = src_y * m_width + src_x;
            int limit = Math.Min (MaxLength, m_width - Math.Max (x, src_x));
            int n = 0;
            while (n < limit && m_pixels[dst+n] == m_pixels[src+n])
                ++n;
            return n;
        }

        static void WriteLength (AiwBitWriter bits, int length)
        {
            if (length < 4)         { bits.Write (1, 1); bits.Write (length - 2, 1); }
            else if (length < 8)    { bits.Write (1, 2); bits.Write (length - 4, 2); }
            else if (length < 16)   { bits.Write (1, 3); bits.Write (length - 8, 3); }
            else if (length < 80)   { bits.Write (1, 4); bits.Write (length - 16, 6); }
            else if (length < 336)  { bits.Write (1, 5); bits.Write (length - 80, 8); }
            else                    { bits.Write (0, 5); bits.Write (length - 336, 10); }
        }
    }
}
