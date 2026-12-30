//! \file       ImageGP4.cs
//! \date       2026 Dec 30
//! \brief      AI5 engine image format (PC-98).
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.
//

using GameRes.Utility;
using System.ComponentModel.Composition;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameRes.Formats.Elf
{
    [Export(typeof(ImageFormat))]
    public class Gp4Format : ImageFormat
    {
        public override string         Tag => "GP4/PC98";
        public override string Description => "AI5 engine image format (PC-98)";
        public override uint     Signature => 0;

        public override ImageMetaData ReadMetaData (IBinaryStream file)
        {
            if (!file.Name.HasExtension (".GP4") || file.Length < Gp4Reader.DataOffset)
                return null;
            var header = file.ReadHeader (9);
            int x      = Binary.BigEndian (header.ToUInt16 (1));
            int y      = Binary.BigEndian (header.ToUInt16 (3));
            int width  = ((Binary.BigEndian (header.ToUInt16 (5)) + 1) >> 3) * 8;
            int height = Binary.BigEndian (header.ToUInt16 (7)) + 1;
            if (width <= 0 || width > 640 || height > 400 || y + height > 400
                || (x >> 3) + width / 8 > Gp4Reader.RowSize)
                return null;
            return new ImageMetaData
            {
                Width   = (uint)width,
                Height  = (uint)height,
                OffsetX = x,
                OffsetY = y,
                BPP     = 4,
            };
        }

        public override ImageData Read (IBinaryStream file, ImageMetaData info)
        {
            var reader = new Gp4Reader (file, info);
            var pixels = reader.Unpack();
            return ImageData.Create (info, PixelFormats.Indexed8, reader.Palette, pixels, info.iWidth);
        }

        public override void Write (Stream file, ImageData image)
        {
            throw new System.NotImplementedException ("Gp4Format.Write not implemented");
        }
    }

    internal class Gp4Reader
    {
        public const int DataOffset = 41;
        public const int RowSize    = 0x50;

        const int MaxInputSize = 0x80000;

        IBinaryStream   m_input;
        ImageMetaData   m_info;
        byte[]          m_data;
        int             m_pos;
        byte[]          m_work = new byte[0x10000];
        int             m_bits;
        int             m_bit_count;
        int             m_overrun;
        int             m_context;
        int             m_limit;
        int             m_wrap;

        public BitmapPalette Palette { get; private set; }

        public Gp4Reader (IBinaryStream input, ImageMetaData info)
        {
            m_input = input;
            m_info = info;
        }

        public byte[] Unpack ()
        {
            m_input.Position = 9;
            Palette = ReadPalette();
            m_input.Position = DataOffset;
            int data_size = (int)System.Math.Min (m_input.Length - DataOffset, MaxInputSize);
            m_data = m_input.ReadBytes (data_size);
            var planes = UnpackPlanes();

            int width = m_info.iWidth;
            var pixels = new byte[width * m_info.iHeight];
            int dst = 0;
            for (int y = 0; y < m_info.iHeight; ++y)
            {
                int src = (m_info.OffsetY + y) * RowSize + (m_info.OffsetX >> 3);
                for (int x = 0; x < width; x += 8, ++src)
                {
                    for (int bit = 7; bit >= 0; --bit)
                    {
                        pixels[dst++] = (byte)(((planes[0][src] >> bit) & 1)
                                            | (((planes[1][src] >> bit) & 1) << 1)
                                            | (((planes[2][src] >> bit) & 1) << 2)
                                            | (((planes[3][src] >> bit) & 1) << 3));
                    }
                }
            }
            return pixels;
        }

        // bit stream is decoded one 4-pixel-wide strip at a time into a 64K work area,
        // then strips are interleaved into four 640x400 bitplanes.
        byte[][] UnpackPlanes ()
        {
            for (int group = 0; group <= 0x10; ++group)
            for (int i = 0; i < 16; ++i)
                m_work[0x42 + group * 16 + i] = (byte)((group + i) & 0xF);

            var planes = new byte[4][];
            for (int p = 0; p < 4; ++p)
                planes[p] = new byte[0x8000];

            int height = m_info.iHeight;
            int position = (m_info.OffsetY * RowSize + (m_info.OffsetX >> 3)) & 0xFFFF;
            int columns = m_info.iWidth >> 3;
            int row_base = 0x154;
            for (;;)
            {
                m_limit = 0;
                UnpackStrip (row_base + 0x12C0);
                m_limit = 0x640;
                UnpackStrip (row_base + 0xC80);
                ++position;
                if (0 == --columns)
                {
                    for (int p = 0; p < 4; ++p)
                    {
                        int src = row_base + p;
                        for (int y = 0; y < height; ++y, src += 4)
                        {
                            planes[p][(position - 1 + y * RowSize) & 0x7FFF] = (byte)(
                                m_work[(src + 0x12C0) & 0xFFFF] << 4 | m_work[(src + 0xC80) & 0xFFFF]);
                        }
                    }
                    break;
                }
                m_limit = 0xC80;
                UnpackStrip (row_base + 0x640);
                m_limit = 0x12C0;
                UnpackStrip (row_base);

                for (int p = 0; p < 4; ++p)
                {
                    int src = row_base + p;
                    for (int y = 0; y < height; ++y, src += 4)
                    {
                        int lo = m_work[(src + 0x12C0) & 0xFFFF];
                        int hi = m_work[(src + 0x640) & 0xFFFF];
                        int word = ((hi << 8 | lo) << 4) & 0xFFFF;
                        int dst = position - 1 + y * RowSize;
                        planes[p][dst & 0x7FFF]       = (byte)(word | m_work[(src + 0xC80) & 0xFFFF]);
                        planes[p][(dst + 1) & 0x7FFF] = (byte)(word >> 8 | m_work[src & 0xFFFF]);
                    }
                }
                int step = (m_wrap + 0x1900) & 0xFFFF;
                row_base = (row_base + step) & 0xFFFF;
                m_wrap = (-step - 0x1900) & 0xFFFF;
                ++position;
                if (0 == --columns)
                    break;
            }
            return planes;
        }

        void UnpackStrip (int dst)
        {
            m_context = 0x10;
            int remaining = m_info.iHeight;
            for (int guard = 0; guard < 0x40000; ++guard)
            {
                if (0 == GetBit())
                {
                    UnpackLiteral (dst);
                    dst = (dst + 4) & 0xFFFF;
                    --remaining;
                }
                else
                {
                    int offset = 0x640;
                    bool same_strip = false;
                    if (GetBit() != 0)
                    {
                        offset = 0;
                        if (0 == GetBit())
                        {
                            same_strip = true;
                        }
                        else
                        {
                            offset = 0x640;
                            do
                            {
                                offset += 0x640;
                            }
                            while (GetBit() != 0);
                        }
                    }
                    int delta;
                    if (!same_strip)
                    {
                        if (m_limit < offset)
                            offset = (offset + m_wrap) & 0xFFFF;
                        delta = GetBits (4) - 8;
                    }
                    else
                    {
                        delta = GetBits (3) - 8;
                        if (-7 == delta)
                            delta = -8;
                        else if (delta < -7)
                            delta -= 8;
                    }
                    int src = (offset + delta * 4 + dst) & 0xFFFF;
                    int length = GetLength();
                    // a run never crosses the strip end; without this a corrupt stream
                    // keeps copying until the guard expires.
                    if (length > remaining)
                        throw new InvalidFormatException();
                    remaining -= length;
                    for (int i = length * 4; i > 0; --i)
                    {
                        m_work[dst] = m_work[src];
                        dst = (dst + 1) & 0xFFFF;
                        src = (src + 1) & 0xFFFF;
                    }
                }
                if (0 == remaining)
                    return;
            }
            throw new InvalidFormatException();
        }

        // decode four pixels using move-to-front tables selected by the previous pixel.
        void UnpackLiteral (int dst)
        {
            int p0 = 0, p1 = 0, p2 = 0, p3 = 0;
            for (int i = 0; i < 4; ++i)
            {
                int table = 0x42 + m_context * 16;
                byte pixel = m_work[table];
                if (GetBit() != 0)
                {
                    int pos = table;
                    do
                    {
                        pos = (pos + 1) & 0xFFFF;
                        byte next = m_work[pos];
                        m_work[pos] = pixel;
                        pixel = next;
                    }
                    while (GetBit() != 0);
                    m_work[table] = pixel;
                }
                p0 = p0 << 1 | (pixel & 1);
                p1 = p1 << 1 | ((pixel >> 1) & 1);
                p2 = p2 << 1 | ((pixel >> 2) & 1);
                p3 = p3 << 1 | ((pixel >> 3) & 1);
                m_context = pixel;
            }
            m_work[dst]                = (byte)p0;
            m_work[(dst + 1) & 0xFFFF] = (byte)p1;
            m_work[(dst + 2) & 0xFFFF] = (byte)p2;
            m_work[(dst + 3) & 0xFFFF] = (byte)p3;
        }

        int GetLength ()
        {
            if (0 == GetBit())
                return 2 + GetBit();
            if (0 == GetBit())
                return 4 + GetBits (2);
            if (0 == GetBit())
                return 8 + GetBits (3);
            int length = GetBits (6) + 0x10;
            if (length < 0x4F)
                return length;
            int high = GetBits (2);
            return (high << 8 | GetBits (8)) + 0x4F;
        }

        int NextByte ()
        {
            if (m_pos < m_data.Length)
                return m_data[m_pos++];
            // decoder may read slightly past the end of a valid stream
            if (++m_overrun > 64)
                throw new InvalidFormatException ("Unexpected end of GP4 stream");
            return 0;
        }

        int GetBit ()
        {
            if (0 == m_bit_count)
            {
                m_bits = NextByte();
                m_bit_count = 8;
            }
            return (m_bits >> --m_bit_count) & 1;
        }

        int GetBits (int count)
        {
            int value = 0;
            while (count --> 0)
                value = value << 1 | GetBit();
            return value;
        }

        BitmapPalette ReadPalette ()
        {
            var colors = new Color[16];
            for (int i = 0; i < colors.Length; ++i)
            {
                int v = Binary.BigEndian (m_input.ReadUInt16());
                int r = (v >>  7) & 0xF;
                int g = (v >> 12) & 0xF;
                int b = (v >>  2) & 0xF;
                colors[i] = Color.FromRgb ((byte)(r * 0x11), (byte)(g * 0x11), (byte)(b * 0x11));
            }
            return new BitmapPalette (colors);
        }
    }
}
