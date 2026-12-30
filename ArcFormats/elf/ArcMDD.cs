//! \file       ArcMDD.cs
//! \brief      elf AIWEngine animation.
//

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameRes.Formats.Strings;

namespace GameRes.Formats.Elf
{
    internal class MddArchive : ArcFile
    {
        public readonly ImageMetaData   Info;
        public readonly BitmapPalette   Palette;

        public MddArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir,
                           ImageMetaData info, BitmapPalette palette)
            : base (arc, impl, dir)
        {
            Info = info;
            Palette = palette;
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class MddOpener : ArchiveFormat
    {
        public override string         Tag { get { return "MDD"; } }
        public override string Description { get { return "AIWEngine animation"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        const int PaletteColors = 236;  // palette entries 10..245
        const int PaletteStart  = 10;

        public MddOpener ()
        {
            Extensions = new string[] { "mdd" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasExtension (".mdd"))
                return null;
            int count = file.View.ReadInt32 (0);
            uint width  = file.View.ReadUInt16 (4);
            uint height = file.View.ReadUInt16 (6);
            if (!IsSaneCount (count) || 0 == width || width > 0x1000 || 0 == height || height > 0x1000)
                return null;
            long palette_offset = 8 + (long)count * 4;
            long data_offset = palette_offset + PaletteColors*3;
            if (data_offset >= file.MaxOffset)
                return null;

            var offsets = new long[count];
            for (int i = 0; i < count; ++i)
            {
                offsets[i] = data_offset + file.View.ReadUInt32 (8 + i*4);
                if (offsets[i] >= file.MaxOffset)
                    return null;
            }
            var base_name = Path.GetFileNameWithoutExtension (file.Name);
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                long next = i+1 < count && offsets[i+1] > offsets[i] ? offsets[i+1] : file.MaxOffset;
                dir.Add (new Entry {
                    Name = string.Format ("{0}#{1:D4}", base_name, i),
                    Type = "image",
                    Offset = offsets[i],
                    Size = (uint)(next - offsets[i]),
                });
            }

            var rgb = file.View.ReadBytes (palette_offset, PaletteColors*3);
            var colors = new Color[256];
            for (int i = 0; i < colors.Length; ++i)
                colors[i] = Colors.Black;
            for (int i = 0; i < PaletteColors; ++i)
                colors[PaletteStart+i] = Color.FromRgb (rgb[i*3], rgb[i*3+1], rgb[i*3+2]);

            var info = new ImageMetaData { Width = width, Height = height, BPP = 8 };
            return new MddArchive (file, this, dir, info, new BitmapPalette (colors));
        }

        public override IImageDecoder OpenImage (ArcFile arc, Entry entry)
        {
            var mdd = (MddArchive)arc;
            var input = arc.OpenBinaryEntry (entry);
            return new MddDecoder (input, mdd.Info, mdd.Palette);
        }

        /// <summary>
        /// Create animation from 8bpp images of equal size, in name order. Palette is
        /// taken from the first frame.
        /// </summary>
        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var entries = list.OrderBy (e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (0 == entries.Count)
                throw new InvalidFormatException();
            if (null != callback)
                callback (entries.Count+1, null, null);

            var frames = new List<byte[]> (entries.Count);
            int width = 0, height = 0;
            IList<Color> colors = null;
            for (int i = 0; i < entries.Count; ++i)
            {
                if (null != callback)
                    callback (i, entries[i], arcStrings.MsgAddingFile);
                using (var file = BinaryStream.FromFile (entries[i].Name))
                {
                    var image = ImageFormat.Read (file);
                    if (null == image || PixelFormats.Indexed8 != image.Bitmap.Format)
                        throw new InvalidFormatException (entries[i].Name + ": 8bpp indexed image expected");
                    if (0 == i)
                    {
                        width = (int)image.Width;
                        height = (int)image.Height;
                        colors = image.Bitmap.Palette.Colors;
                    }
                    else if (width != image.Width || height != image.Height
                             || !colors.SequenceEqual (image.Bitmap.Palette.Colors))
                        throw new InvalidFormatException (entries[i].Name + ": size or palette differs");
                    var bitmap = new TransformedBitmap (image.Bitmap, new ScaleTransform (1, -1));
                    var pixels = new byte[width*height];
                    bitmap.CopyPixels (pixels, width, 0);
                    frames.Add (MddPacker.Pack (pixels, width, height));
                }
            }
            if (null != callback)
                callback (entries.Count, null, arcStrings.MsgWritingIndex);

            using (var mdd = new BinaryWriter (output, System.Text.Encoding.ASCII, true))
            {
                mdd.Write (frames.Count);
                mdd.Write ((ushort)width);
                mdd.Write ((ushort)height);
                uint offset = 0;
                foreach (var frame in frames)
                {
                    mdd.Write (offset);
                    offset = checked (offset + (uint)frame.Length);
                }
                for (int i = PaletteStart; i < PaletteStart+PaletteColors; ++i)
                {
                    var color = i < colors.Count ? colors[i] : Colors.Black;
                    mdd.Write (color.R);
                    mdd.Write (color.G);
                    mdd.Write (color.B);
                }
                foreach (var frame in frames)
                    mdd.Write (frame);
            }
        }
    }

    internal static class MddTables
    {
        public static readonly int[] Near = { -1, -2, -4, -6, -8, -12, -16, -20 };
        public static readonly int[] Row  = { -20, -16, -12, -8, -6, -4, -2, -1, 0, 1, 2, 4, 6, 8, 12, 16 };
    }

    internal sealed class MddDecoder : BinaryImageDecoder
    {
        BitmapPalette   m_palette;

        public MddDecoder (IBinaryStream input, ImageMetaData info, BitmapPalette palette)
            : base (input, info)
        {
            m_palette = palette;
        }

        protected override ImageData GetImageData ()
        {
            int width = (int)Info.Width;
            var pixels = new byte[width * (int)Info.Height];
            m_input.Position = 0;
            Unpack (m_input.AsStream, pixels, width);
            // frames are stored bottom-up
            return ImageData.CreateFlipped (Info, PixelFormats.Indexed8, m_palette, pixels, width);
        }

        internal static void Unpack (Stream input, byte[] output, int width)
        {
            // first row of the stream is the last row of the bottom-up buffer
            for (int row = output.Length - width; row >= 0; row -= width)
            {
                for (int x = 0; x < width; )
                {
                    int ctl = input.ReadByte();
                    if (-1 == ctl)
                        return;
                    if (0 == (ctl & 0x80))
                    {
                        for (int count = ctl; count > 0 && x < width; --count)
                        {
                            int b = input.ReadByte();
                            if (-1 == b)
                                return;
                            output[row + x++] = (byte)b;
                        }
                        continue;
                    }
                    int offset;
                    if (0 != (ctl & 0x70))
                        offset = MddTables.Row[ctl & 0xF] + width * (ctl >> 4 & 7);
                    else
                        offset = MddTables.Near[ctl & 7];
                    int length = input.ReadByte();
                    if (-1 == length)
                        return;
                    for (length += 2; length > 0 && x < width; --length, ++x)
                    {
                        int src = row + x + offset;
                        if (src >= 0 && src < output.Length)
                            output[row + x] = output[src];
                    }
                }
            }
        }
    }

    internal static class MddPacker
    {
        const int MaxLiteral = 127;
        const int MaxMatch   = 255;

        /// <param name="pixels">Bottom-up frame.</param>
        public static byte[] Pack (byte[] pixels, int width, int height)
        {
            using (var output = new MemoryStream())
            {
                for (int row = width * (height-1); row >= 0; row -= width)
                {
                    int literal = 0;    // start of pending literal run
                    int x = 0;
                    while (x < width)
                    {
                        byte ctl;
                        int length = FindMatch (pixels, width, row, x, out ctl);
                        if (length < 3)
                        {
                            ++x;
                            continue;
                        }
                        WriteLiterals (output, pixels, row + literal, x - literal);
                        output.WriteByte (ctl);
                        output.WriteByte ((byte)(length - 2));
                        x += length;
                        literal = x;
                    }
                    WriteLiterals (output, pixels, row + literal, width - literal);
                }
                return output.ToArray();
            }
        }

        static void WriteLiterals (Stream output, byte[] pixels, int pos, int count)
        {
            while (count > 0)
            {
                int n = Math.Min (count, MaxLiteral);
                output.WriteByte ((byte)n);
                output.Write (pixels, pos, n);
                pos += n;
                count -= n;
            }
        }

        static int FindMatch (byte[] pixels, int width, int row, int x, out byte ctl)
        {
            int best = 0;
            ctl = 0;
            int limit = Math.Min (MaxMatch, width - x);
            // rows == 0 selects the short same-row table
            for (int rows = 0; rows < 8; ++rows)
            {
                var table = 0 == rows ? MddTables.Near : MddTables.Row;
                for (int i = 0; i < table.Length; ++i)
                {
                    int src = row + x + table[i] + width * rows;
                    // source has to be decoded already: earlier in this row, or in a previous row
                    bool same_row = src >= row && src < row + x;
                    if (!same_row && (src < row + width || src >= pixels.Length))
                        continue;
                    int n = 0;
                    while (n < limit && src + n < pixels.Length && pixels[src+n] == pixels[row+x+n]
                           && (src + n < row + x + n || src >= row + width))
                        ++n;
                    if (n > best)
                    {
                        best = n;
                        ctl = (byte)(0x80 | rows << 4 | i);
                    }
                }
            }
            return best;
        }
    }
}
