//! \file       ArcANM.cs
//! \brief      Sogna animation resource.
//

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameRes.Formats.Strings;

namespace GameRes.Formats.Sogna
{
    internal class AnmEntry : Entry
    {
        public ImageMetaData    Info;
    }

    internal class AnmArchive : ArcFile
    {
        public readonly BitmapPalette   Palette;
        public readonly bool            IsCompressed;

        public AnmArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir,
                           BitmapPalette palette, bool is_compressed)
            : base (arc, impl, dir)
        {
            Palette = palette;
            IsCompressed = is_compressed;
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class AnmOpener : ArchiveFormat
    {
        public override string         Tag { get { return "ANM/SOGNA"; } }
        public override string Description { get { return "Sogna animation resource"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        const int PaletteSize = 0x300;
        const int IndexOffset = PaletteSize + 4;    // frame offsets are relative to this
        const int FrameHeaderSize = 8;
        const byte PadColor = 12;

        public AnmOpener ()
        {
            Extensions = new string[] { "anm" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasExtension (".anm") || file.MaxOffset <= IndexOffset)
                return null;
            int count = file.View.ReadUInt16 (PaletteSize);
            int flags = file.View.ReadUInt16 (PaletteSize+2);
            if (0 == count || IndexOffset + count*4L > file.MaxOffset)
                return null;

            var offsets = new long[count+1];
            offsets[count] = file.MaxOffset;
            for (int i = 0; i < count; ++i)
                offsets[i] = IndexOffset + (long)file.View.ReadUInt32 (IndexOffset + i*4);

            var base_name = Path.GetFileNameWithoutExtension (file.Name);
            var dir = new List<Entry> (count);
            long min_offset = IndexOffset + count*4L;
            for (int i = 0; i < count; ++i)
            {
                long offset = offsets[i];
                long size = offsets[i+1] - offset - FrameHeaderSize;
                if (offset < min_offset || size < 0 || offsets[i+1] > file.MaxOffset)
                    return null;
                var info = new ImageMetaData {
                    OffsetX = file.View.ReadUInt16 (offset),
                    OffsetY = file.View.ReadUInt16 (offset+2),
                    Width   = file.View.ReadUInt16 (offset+4),
                    Height  = file.View.ReadUInt16 (offset+6),
                    BPP = 8,
                };
                if (0 == info.Width || info.Width > 0x1000 || 0 == info.Height || info.Height > 0x1000)
                    return null;
                dir.Add (new AnmEntry {
                    Name = string.Format ("{0}#{1:D4}", base_name, i),
                    Type = "image",
                    Offset = offset + FrameHeaderSize,
                    Size = (uint)size,
                    Info = info,
                });
                min_offset = offset + FrameHeaderSize;
            }

            var bgr = file.View.ReadBytes (0, PaletteSize);
            var colors = new Color[256];
            for (int i = 0; i < colors.Length; ++i)
                colors[i] = Color.FromRgb (bgr[i*3+2], bgr[i*3+1], bgr[i*3]);

            return new AnmArchive (file, this, dir, new BitmapPalette (colors), 0 == (flags & 0x8000));
        }

        public override IImageDecoder OpenImage (ArcFile arc, Entry entry)
        {
            var anm = (AnmArchive)arc;
            var frame = (AnmEntry)entry;
            var input = arc.OpenBinaryEntry (entry);
            return new AnmDecoder (input, frame.Info, anm.Palette, anm.IsCompressed);
        }

        /// <summary>
        /// Create compressed animation from 8bpp images, in name order. Frame positions are
        /// taken from image offsets, palette from the first frame.
        /// </summary>
        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var entries = list.OrderBy (e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (0 == entries.Count || entries.Count > ushort.MaxValue)
                throw new InvalidFormatException();
            if (null != callback)
                callback (entries.Count+1, null, null);

            var frames = new List<byte[]> (entries.Count);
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
                    if (null == colors)
                        colors = image.Bitmap.Palette.Colors;
                    else if (!colors.SequenceEqual (image.Bitmap.Palette.Colors))
                        throw new InvalidFormatException (entries[i].Name + ": palette differs");

                    int width = (int)image.Width;
                    int height = (int)image.Height;
                    int stride = (width + 3) & ~3; // compression works on 4 pixel wide columns
                    var pixels = new byte[stride*height];
                    image.Bitmap.CopyPixels (pixels, stride, 0);
                    for (int y = 0; y < height; ++y)
                        for (int x = width; x < stride; ++x)
                            pixels[y*stride+x] = PadColor;

                    using (var mem = new MemoryStream())
                    using (var frame = new BinaryWriter (mem))
                    {
                        frame.Write ((ushort)image.OffsetX);
                        frame.Write ((ushort)image.OffsetY);
                        frame.Write ((ushort)stride);
                        frame.Write ((ushort)height);
                        frame.Write (AnmCompression.Pack (pixels, stride, height));
                        frame.Flush();
                        frames.Add (mem.ToArray());
                    }
                }
            }
            if (null != callback)
                callback (entries.Count, null, arcStrings.MsgWritingIndex);

            using (var anm = new BinaryWriter (output, System.Text.Encoding.ASCII, true))
            {
                for (int i = 0; i < 256; ++i)
                {
                    var color = i < colors.Count ? colors[i] : Colors.Black;
                    anm.Write (color.B);
                    anm.Write (color.G);
                    anm.Write (color.R);
                }
                anm.Write ((ushort)frames.Count);
                anm.Write ((ushort)0); // flags: compressed
                uint offset = (uint)frames.Count * 4;
                foreach (var frame in frames)
                {
                    anm.Write (offset);
                    offset = checked (offset + (uint)frame.Length);
                }
                foreach (var frame in frames)
                    anm.Write (frame);
            }
        }
    }

    internal sealed class AnmDecoder : BinaryImageDecoder
    {
        BitmapPalette   m_palette;
        bool            m_compressed;

        public AnmDecoder (IBinaryStream input, ImageMetaData info, BitmapPalette palette, bool compressed)
            : base (input, info)
        {
            m_palette = palette;
            m_compressed = compressed;
        }

        protected override ImageData GetImageData ()
        {
            int width = (int)Info.Width;
            int height = (int)Info.Height;
            m_input.Position = 0;
            var data = m_input.ReadBytes ((int)m_input.Length);
            byte[] pixels;
            if (m_compressed)
                pixels = AnmCompression.Unpack (data, width, height);
            else
            {
                pixels = new byte[width*height];
                Buffer.BlockCopy (data, 0, pixels, 0, Math.Min (data.Length, pixels.Length));
            }
            return ImageData.Create (Info, PixelFormats.Indexed8, m_palette, pixels, width);
        }
    }

    /// <summary>
    /// RLE over 4 pixel wide columns. A 4 byte block that repeats the previous one is
    /// followed by the count of further copies (0 means 256 + next byte).
    /// </summary>
    internal static class AnmCompression
    {
        const int MaxRepeat = 511;

        public static byte[] Unpack (byte[] input, int width, int height)
        {
            var output = new byte[width*height];
            int src = 0, dst = 0, column = 0;
            int previous = -1;  // position of the previous literal block
            while (column < width && src + 4 <= input.Length)
            {
                int block = src;
                src += 4;
                int count = 1;
                bool repeat = previous >= 0 && input[block]   == input[previous]
                                            && input[block+1] == input[previous+1]
                                            && input[block+2] == input[previous+2]
                                            && input[block+3] == input[previous+3];
                if (repeat)
                {
                    if (src >= input.Length)
                        break;
                    count = input[src++];
                    if (0 == count && src < input.Length)
                        count = 256 + input[src++];
                }
                previous = repeat ? -1 : block;
                for (; count > 0; --count)
                {
                    for (int i = 0; i < 4 && dst < output.Length; ++i)
                        output[dst++] = input[block+i];
                    dst += width - 4;
                }
                if (dst >= output.Length)
                {
                    column += 4;
                    dst = column;
                    previous = -1;
                }
            }
            return output;
        }

        /// <param name="width">Frame width, multiple of 4.</param>
        public static byte[] Pack (byte[] pixels, int width, int height)
        {
            using (var output = new MemoryStream())
            {
                for (int column = 0; column < width; column += 4)
                {
                    uint previous = 0;
                    bool has_previous = false;
                    int repeat = 0;
                    for (int y = 0; y < height; ++y)
                    {
                        uint block = BitConverter.ToUInt32 (pixels, y*width + column);
                        if (has_previous && block == previous)
                        {
                            if (++repeat == MaxRepeat || y == height-1)
                            {
                                WriteRun (output, previous, repeat);
                                repeat = 0;
                                has_previous = false;
                            }
                            continue;
                        }
                        if (repeat > 0)
                        {
                            WriteRun (output, previous, repeat);
                            repeat = 0;
                        }
                        WriteBlock (output, block);
                        previous = block;
                        has_previous = true;
                    }
                }
                return output.ToArray();
            }
        }

        static void WriteBlock (Stream output, uint block)
        {
            output.Write (BitConverter.GetBytes (block), 0, 4);
        }

        static void WriteRun (Stream output, uint block, int count)
        {
            WriteBlock (output, block);
            if (count < 256)
                output.WriteByte ((byte)count);
            else
            {
                output.WriteByte (0);
                output.WriteByte ((byte)(count - 256));
            }
        }
    }
}
