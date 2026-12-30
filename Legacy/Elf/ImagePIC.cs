//! \file       ImagePIC.cs
//! \date       2026 Dec 30
//! \brief      Elf AI engine image format (PC-98).
//

using System.ComponentModel.Composition;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameRes.Formats.Elf
{
    /// <summary>
    /// 8-color PC-98 image.
    /// </summary>
    /// <remarks>
    /// Header: two bytes of unknown meaning, width in 8-pixel units, height in lines.
    /// The packed stream that follows is described in <see cref="PicReader.Unpack"/>.
    /// </remarks>
    [Export(typeof(ImageFormat))]
    public class PicAiFormat : ImageFormat
    {
        public override string         Tag => "PIC/AI";
        public override string Description => "Elf AI engine image format (PC-98)";
        public override uint     Signature => 0;

        public override ImageMetaData ReadMetaData (IBinaryStream file)
        {
            // there's no signature, so rely on extension and screen dimensions
            if (!file.Name.HasExtension (".PIC") || file.Length <= PicReader.HeaderSize)
                return null;
            var header = file.ReadHeader (PicReader.HeaderSize);
            int width  = header[2];
            int height = header[3];
            if (0 == width || width > PicReader.MaxWidth || 0 == height)
                return null;
            return new ImageMetaData
            {
                Width  = (uint)width * 8,
                Height = (uint)height,
                BPP    = 3,
            };
        }

        public override ImageData Read (IBinaryStream file, ImageMetaData info)
        {
            var reader = new PicReader (file, info.iWidth / 8, info.iHeight);
            var pixels = reader.Unpack();
            return ImageData.Create (info, PixelFormats.Indexed8, PicReader.Palette, pixels, info.iWidth);
        }

        public override void Write (Stream file, ImageData image)
        {
            throw new System.NotImplementedException ("PicAiFormat.Write not implemented");
        }
    }

    internal sealed class PicReader
    {
        public const int HeaderSize = 4;
        public const int MaxWidth   = 80; // 640 pixels

        const byte Escape = 0xE9;

        // color index bits are (red, green, blue)
        public static readonly BitmapPalette Palette = new BitmapPalette (new[]
        {
            Color.FromRgb (0x00, 0x00, 0x00),
            Color.FromRgb (0x00, 0x00, 0xFF),
            Color.FromRgb (0x00, 0xFF, 0x00),
            Color.FromRgb (0x00, 0xFF, 0xFF),
            Color.FromRgb (0xFF, 0x00, 0x00),
            Color.FromRgb (0xFF, 0x00, 0xFF),
            Color.FromRgb (0xFF, 0xFF, 0x00),
            Color.FromRgb (0xFF, 0xFF, 0xFF),
        });

        readonly IBinaryStream  m_input;
        readonly int            m_width;    // in 8-pixel cells
        readonly int            m_height;

        public PicReader (IBinaryStream input, int width, int height)
        {
            m_input = input;
            m_width = width;
            m_height = height;
        }

        /// <summary>
        /// Unpack image into one byte per pixel.
        /// </summary>
        /// <remarks>
        /// The stream fills the image one 8-pixel-wide column at a time, top to bottom.  Each
        /// cell is a (blue, red, green) triple of bit planes:
        /// <list type="bullet">
        /// <item><c>b r g</c> : literal cell, when b is not 0xE9.</item>
        /// <item><c>E9 E9 r g</c> : literal cell whose blue byte is 0xE9.</item>
        /// <item><c>E9 row n</c> : copy (n &amp; 0x3F)+1 cells starting at <c>row</c>, taken from the
        /// previous column if n &gt;= 0x40, otherwise from the current one.</item>
        /// </list>
        /// </remarks>
        public byte[] Unpack ()
        {
            // cells are stored column-major, packed as blue | red << 8 | green << 16.
            // zero-initialization matches the decoder's view of not yet written cells.
            var cells = new int[m_width * m_height];
            m_input.Position = HeaderSize;
            for (int dst = 0; dst < cells.Length; )
            {
                int b = m_input.ReadByte();
                if (-1 == b) // stream may end between commands, leaving the rest blank
                    break;
                if (b == Escape)
                {
                    int row = NextByte();
                    if (row != Escape)
                    {
                        dst = CopyRun (cells, dst, row, NextByte());
                        continue;
                    }
                }
                int red = NextByte();
                int green = NextByte();
                cells[dst++] = b | red << 8 | green << 16;
            }
            return ToPixels (cells, m_width, m_height);
        }

        /// <summary>Execute a copy command and return the new destination.</summary>
        int CopyRun (int[] cells, int dst, int row, int code)
        {
            int count = (code & 0x3F) + 1;
            // distance back to the source column; fixed for the whole run
            int back = code >= 0x40 ? m_height : 0;
            for (int k = 0; k < count && dst < cells.Length; ++k, ++dst)
            {
                // source column follows the destination across column boundaries
                int from = dst - dst % m_height - back + (row + k) % m_height;
                cells[dst] = from >= 0 ? cells[from] : 0;
            }
            return dst;
        }

        int NextByte ()
        {
            int b = m_input.ReadByte();
            if (-1 == b)
                throw new InvalidFormatException ("Unexpected end of PIC stream");
            return b;
        }

        static byte[] ToPixels (int[] cells, int width, int height)
        {
            int stride = width * 8;
            var pixels = new byte[stride * height];
            int src = 0;
            for (int x = 0; x < width; ++x)
            {
                int dst = x * 8;
                for (int y = 0; y < height; ++y, dst += stride)
                {
                    int cell = cells[src++];
                    int blue = cell, red = cell >> 8, green = cell >> 16;
                    // most significant bit is the leftmost pixel
                    for (int i = 0; i < 8; ++i)
                    {
                        int bit = 7 - i;
                        pixels[dst+i] = (byte)(((red   >> bit) & 1) << 2
                                             | ((green >> bit) & 1) << 1
                                             | ((blue  >> bit) & 1));
                    }
                }
            }
            return pixels;
        }
    }
}
