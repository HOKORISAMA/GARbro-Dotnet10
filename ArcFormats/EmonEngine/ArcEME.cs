//! \file       ArcEME.cs
//! \date       Tue Mar 15 08:13:00 2016
//! \brief      Emon Engine (えもんエンジン) resource archives.
//
// Copyright (C) 2016-2017 by morkt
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

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameRes.Compression;
using GameRes.Formats.Strings;
using GameRes.Utility;

namespace GameRes.Formats.EmonEngine
{
    public class EmeOptions : ResourceOptions
    {
        /// <summary>40-byte cipher key as 80 hex digits. Empty means no encryption.</summary>
        public string Key { get; set; }
    }

    [Export(typeof(ArchiveFormat))]
    public class EmeOpener : ArchiveFormat
    {
        public override string         Tag { get { return "EME"; } }
        public override string Description { get { return "Emon Engine resource archive"; } } // 'えもんエンジン'
        public override uint     Signature { get { return 0x44455252; } } // 'RREDATA'
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        public EmeOpener ()
        {
            Extensions = new string[] { "eme", "rre" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.View.AsciiEqual (4, "ATA "))
                return null;
            int count = file.View.ReadInt32 (file.MaxOffset-4);
            if (!IsSaneCount (count))
                return null;

            uint index_size = (uint)count * 0x60;
            var index_offset = file.MaxOffset - 4 - index_size;
            var key = file.View.ReadBytes (index_offset - 40, 40);
            var index = file.View.ReadBytes (index_offset, index_size);

            int current_offset = 0;
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                Decrypt (index, current_offset, 0x60, key);
                var name = Binary.GetCString (index, current_offset, 0x40);
                var entry = FormatCatalog.Instance.Create<EmEntry> (name);
                entry.LzssFrameSize = LittleEndian.ToUInt16 (index, current_offset+0x40);
                entry.LzssInitPos   = LittleEndian.ToUInt16 (index, current_offset+0x42);
                if (entry.LzssFrameSize != 0)
                    entry.LzssInitPos = (entry.LzssFrameSize - entry.LzssInitPos) % entry.LzssFrameSize;
                entry.SubType       = LittleEndian.ToInt32  (index, current_offset+0x48);
                entry.Size          = LittleEndian.ToUInt32 (index, current_offset+0x4C);
                entry.UnpackedSize  = LittleEndian.ToUInt32 (index, current_offset+0x50);
                entry.Offset        = LittleEndian.ToUInt32 (index, current_offset+0x54);
                entry.IsPacked      = entry.UnpackedSize != entry.Size;
                if (!entry.CheckPlacement (file.MaxOffset))
                    return null;
                if (3 == entry.SubType)
                    entry.Type = "script";
                else if (4 == entry.SubType)
                    entry.Type = "image";
                dir.Add (entry);
                current_offset += 0x60;
            }
            return new EmeArchive (file, this, dir, key);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var ement = entry as EmEntry;
            var emarc = arc as EmeArchive;
            if (null == ement || null == emarc)
                return base.OpenEntry (arc, entry);
            if (3 == ement.SubType)
                return OpenScript (emarc, ement);
            else if (5 == ement.SubType && entry.Size > 4)
                return OpenT5 (emarc, ement);
            else
                return base.OpenEntry (arc, entry);
        }

        Stream OpenScript (EmeArchive arc, EmEntry entry)
        {
            var header = arc.File.View.ReadBytes (entry.Offset, 12);
            Decrypt (header, 0, 12, arc.Key);
            if (0 == entry.LzssFrameSize)
            {
                var input = arc.File.CreateStream (entry.Offset+12, entry.Size);
                return new PrefixStream (header, input);
            }
            // Header: tail packed size, tail unpacked size, unknown.
            // The tail block is stored before the main block, and UnpackedSize counts
            // the main block only.
            uint tail_packed = LittleEndian.ToUInt32 (header, 0);
            int tail_size = LittleEndian.ToInt32 (header, 4);
            if (0 != tail_size)
            {
                int main_size = (int)entry.UnpackedSize;
                var data = new byte[checked(main_size + tail_size)];
                Unpack (arc, entry, entry.Offset+12+tail_packed, entry.Size, data, 0, main_size);
                Unpack (arc, entry, entry.Offset+12, tail_packed, data, main_size, tail_size);
                return new BinMemoryStream (data, entry.Name);
            }
            else
            {
                var input = arc.File.CreateStream (entry.Offset+12, entry.Size);
                var lzss = new LzssStream (input);
                lzss.Config.FrameSize = entry.LzssFrameSize;
                lzss.Config.FrameInitPos = entry.LzssInitPos;
                return lzss;
            }
        }

        void Unpack (EmeArchive arc, EmEntry entry, long offset, uint packed_size, byte[] output, int pos, int count)
        {
            using (var input = arc.File.CreateStream (offset, packed_size))
            using (var lzss = new LzssStream (input))
            {
                lzss.Config.FrameSize = entry.LzssFrameSize;
                lzss.Config.FrameInitPos = entry.LzssInitPos;
                if (lzss.Read (output, pos, count) != count)
                    throw new EndOfStreamException();
            }
        }

        public override IImageDecoder OpenImage (ArcFile arc, Entry entry)
        {
            const int header_size = 32;
            var ement = (EmEntry)entry;
            if (ement.SubType != 4)
                return base.OpenImage (arc, entry);
            var emarc = (EmeArchive)arc;
            var header = arc.File.View.ReadBytes (entry.Offset, header_size);
            Decrypt (header, 0, header_size, emarc.Key);
            var info = new EmMetaData {
                LzssFrameSize = ement.LzssFrameSize,
                LzssInitPos = ement.LzssInitPos,
                BPP = header.ToUInt16 (0) & 0xFF,
                Width = header.ToUInt16 (2),
                Height = header.ToUInt16 (4),
                Colors = header.ToUInt16 (6),
                Stride = header.ToInt32 (8),
                OffsetX = header.ToInt32 (0xC),
                OffsetY = header.ToInt32 (0x10),
                DataOffset = header_size,
            };
            uint entry_size = entry.Size + header_size;
            if (0 != info.Colors && header[0] != 7)
                entry_size += (uint)Math.Max (info.Colors, 3) * 4;
            var input = arc.File.CreateStream (entry.Offset, entry_size);
            return new EmeImageDecoder (input, info);
        }

        Stream OpenT5 (EmeArchive arc, EmEntry entry)
        {
            var header = arc.File.View.ReadBytes (entry.Offset, 4);
            Decrypt (header, 0, 4, arc.Key);
            var input = arc.File.CreateStream (entry.Offset+4, entry.Size-4);
            return new PrefixStream (header, input);
        }

        #region Archive creation

        const int FrameSize = 0x1000;
        const int FrameInitPos = 0xFEE;

        public override ResourceOptions GetDefaultOptions ()
        {
            return new EmeOptions { Key = "" };
        }

        public override ResourceOptions GetOptions (object widget)
        {
            var w = widget as GUI.CreateEMEWidget;
            if (null == w)
                return GetDefaultOptions();
            return new EmeOptions { Key = w.Key.Text };
        }

        public override object GetCreationWidget ()
        {
            return new GUI.CreateEMEWidget();
        }

        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var key = ParseKey (GetOptions<EmeOptions> (options).Key);
            var encoding = Encodings.cp932.WithFatalFallback();
            var used_names = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
            var records = new List<byte[]>();
            int callback_count = 0;

            var writer = new BinaryWriter (output, Encoding.ASCII, true);
            long start = output.Position;
            writer.Write (Encoding.ASCII.GetBytes ("RREDATA "));

            foreach (var entry in list)
            {
                string name = Path.GetFileName (entry.Name);
                int subtype = 0;
                if (name.HasExtension (".txt"))
                    subtype = 3;
                else if (name.HasExtension (".png") || name.HasExtension (".bmp"))
                {
                    subtype = 4;
                    // the game looks images up by their .bmp name
                    name = Path.ChangeExtension (name, ".bmp");
                }
                if (!used_names.Add (name))
                    throw new InvalidFileName (entry.Name, "Duplicate file name in archive.");

                byte[] name_bytes;
                try
                {
                    name_bytes = encoding.GetBytes (name);
                }
                catch (EncoderFallbackException X)
                {
                    throw new InvalidFileName (entry.Name, arcStrings.MsgIllegalCharacters, X);
                }
                if (name_bytes.Length >= 0x40)
                    throw new InvalidFileName (entry.Name, "File name is too long.");

                if (null != callback)
                    callback (callback_count++, entry, arcStrings.MsgAddingFile);

                long offset = output.Position - start;
                uint packed_size, unpacked_size;
                if (3 == subtype)
                {
                    var data = File.ReadAllBytes (entry.Name);
                    var body = LzssCompress (data);
                    // zero tail sizes: the script is stored as a single block
                    var header = new byte[12];
                    Encrypt (header, 0, header.Length, key);
                    writer.Write (header);
                    writer.Write (body);
                    packed_size = (uint)body.Length;
                    unpacked_size = (uint)data.Length;
                }
                else if (4 == subtype)
                {
                    byte[] pixels;
                    var header = EncodeImage (entry.Name, out pixels);
                    var body = LzssCompress (pixels);
                    Encrypt (header, 0, header.Length, key);
                    writer.Write (header);
                    writer.Write (body);
                    packed_size = (uint)body.Length;
                    unpacked_size = (uint)pixels.Length;
                }
                else
                {
                    writer.Flush();
                    using (var input = File.OpenRead (entry.Name))
                    {
                        packed_size = unpacked_size = checked ((uint)input.Length);
                        input.CopyTo (output);
                    }
                }
                if (output.Position - start > uint.MaxValue)
                    throw new FileSizeException();

                var record = new byte[0x60];
                name_bytes.CopyTo (record, 0);
                LittleEndian.Pack ((ushort)FrameSize, record, 0x40);
                LittleEndian.Pack ((ushort)(FrameSize - FrameInitPos), record, 0x42);
                LittleEndian.Pack (3 == subtype ? 1u : 4 == subtype ? 0x10u : 0x20400000u, record, 0x44);
                LittleEndian.Pack (subtype, record, 0x48);
                LittleEndian.Pack (packed_size, record, 0x4C);
                LittleEndian.Pack (unpacked_size, record, 0x50);
                LittleEndian.Pack ((uint)offset, record, 0x54);
                Encrypt (record, 0, record.Length, key);
                records.Add (record);
            }

            if (null != callback)
                callback (callback_count++, null, arcStrings.MsgWritingIndex);
            writer.Write (key);
            foreach (var record in records)
                writer.Write (record);
            writer.Write (records.Count);
            writer.Flush();
        }

        static byte[] ParseKey (string hex)
        {
            hex = (hex ?? "").Replace (" ", "").Replace ("-", "").Trim();
            if (0 == hex.Length)
                return new byte[40]; // all zero operations: no encryption
            if (hex.Length != 80)
                throw new FormatException ("EME key must be 80 hex digits (40 bytes).");
            var key = new byte[40];
            for (int i = 0; i < key.Length; ++i)
                key[i] = Convert.ToByte (hex.Substring (i*2, 2), 16);
            for (int i = 0; i < 8; ++i)
            {
                // blocks are 12, 32 and 96 bytes: reject keys that can't be reversed for them
                uint k = LittleEndian.ToUInt32 (key, 8 + i*4);
                if (4 == key[i] && 0 == (k & 1) || 8 == key[i] && (0 == (k & 1) || 0 == k % 3))
                    throw new FormatException ("EME key is not reversible, check the hex digits.");
            }
            return key;
        }

        /// <summary>
        /// Build the 32-byte image header and the uncompressed pixel rows.
        /// </summary>
        static byte[] EncodeImage (string filename, out byte[] pixels)
        {
            using (var input = BinaryStream.FromFile (filename))
            {
                var image = ImageFormat.Read (input);
                if (null == image)
                    throw new InvalidFormatException (string.Format ("{0}: unrecognized image", filename));
                BitmapSource bitmap = image.Bitmap;
                int width = bitmap.PixelWidth;
                int height = bitmap.PixelHeight;
                if (width > ushort.MaxValue || height > ushort.MaxValue)
                    throw new InvalidFormatException (string.Format ("{0}: image is too large", filename));

                int bpp = 7; // grayscale
                if (bitmap.Format != PixelFormats.Gray8)
                {
                    var bgra = new FormatConvertedBitmap (bitmap, PixelFormats.Bgra32, null, 0);
                    var buffer = new byte[width * height * 4];
                    bgra.CopyPixels (buffer, width * 4, 0);
                    bpp = 24;
                    for (int i = 3; i < buffer.Length; i += 4)
                        if (buffer[i] != 0xFF)
                        {
                            bpp = 32;
                            break;
                        }
                    var format = 32 == bpp ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
                    bitmap = new FormatConvertedBitmap (bitmap, format, null, 0);
                }
                int bytes_per_pixel = 7 == bpp ? 1 : bpp / 8;
                int row_size = width * bytes_per_pixel;
                int stride = (row_size + 3) & ~3;
                var rows = new byte[stride * height];
                bitmap.CopyPixels (rows, stride, 0);

                if (7 == bpp)
                    pixels = rows; // grayscale is stored top-down
                else
                {
                    pixels = new byte[rows.Length]; // colour is stored bottom-up
                    for (int y = 0; y < height; ++y)
                        Buffer.BlockCopy (rows, y * stride, pixels, (height-1-y) * stride, row_size);
                }

                var header = new byte[32];
                header[0] = (byte)bpp;
                LittleEndian.Pack ((ushort)width, header, 2);
                LittleEndian.Pack ((ushort)height, header, 4);
                LittleEndian.Pack (stride, header, 8);
                LittleEndian.Pack (image.OffsetX, header, 0xC);
                LittleEndian.Pack (image.OffsetY, header, 0x10);
                return header;
            }
        }

        static byte[] LzssCompress (byte[] data)
        {
            const int MinMatch = 3, MaxMatch = 18, MaxChain = 4096;
            var head = new int[1 << 15];        // hash -> last position
            var prev = new int[FrameSize];      // ring buffer of previous positions with same hash
            for (int i = 0; i < head.Length; ++i)
                head[i] = -1;

            var output = new MemoryStream();
            var group = new byte[17];
            int used = 1, bit = 0, pos = 0;

            while (pos < data.Length)
            {
                int best = 0, from = 0;
                if (pos + MinMatch <= data.Length)
                {
                    int limit = Math.Min (MaxMatch, data.Length - pos);
                    int j = head[Hash (data, pos)];
                    for (int n = 0; j >= 0 && pos - j <= FrameSize - MaxMatch && n < MaxChain; ++n, j = prev[j & (FrameSize-1)])
                    {
                        int len = 0;
                        while (len < limit && data[j + len] == data[pos + len])
                            ++len;
                        if (len > best)
                        {
                            best = len;
                            from = j;
                            if (len == limit)
                                break;
                        }
                    }
                }

                int step = 1;
                if (best >= MinMatch)
                {
                    int offset = (FrameInitPos + from) & (FrameSize - 1);
                    group[used++] = (byte)offset;
                    group[used++] = (byte)(((offset >> 4) & 0xF0) | (best - MinMatch));
                    step = best;
                }
                else
                {
                    group[0] |= (byte)(1 << bit);
                    group[used++] = data[pos];
                }

                for (; step > 0; --step, ++pos)
                    if (pos + MinMatch <= data.Length)
                    {
                        int h = Hash (data, pos);
                        prev[pos & (FrameSize-1)] = head[h];
                        head[h] = pos;
                    }

                if (8 == ++bit)
                {
                    output.Write (group, 0, used);
                    group[0] = 0;
                    used = 1;
                    bit = 0;
                }
            }
            if (bit > 0)
                output.Write (group, 0, used);
            return output.ToArray();
        }

        static int Hash (byte[] data, int i)
        {
            return ((data[i] << 10) ^ (data[i+1] << 5) ^ data[i+2]) & 0x7FFF;
        }

        /// <summary>Inverse of <see cref="Decrypt"/>.</summary>
        internal static void Encrypt (byte[] buffer, int offset, int length, byte[] routine)
        {
            int words = length / 4;
            for (int i = 0; i < 8; ++i)
            {
                uint key = LittleEndian.ToUInt32 (routine, 8 + i*4);
                int op = routine[i];
                if (8 == op)
                {
                    var src = new byte[length];
                    Buffer.BlockCopy (buffer, offset, src, 0, length);
                    int x = 0;
                    for (int j = 0; j < length; ++j)
                    {
                        x = (int)((x + (long)key) % length);
                        buffer[offset+j] = src[x];
                    }
                    continue;
                }
                if (1 != op && 2 != op && 4 != op)
                    continue;
                uint chain = key;
                for (int j = 0; j < words; ++j)
                {
                    int pos = offset + j*4;
                    uint v = LittleEndian.ToUInt32 (buffer, pos);
                    if (1 == op)
                        v ^= key;
                    else if (2 == op)
                        v = chain ^= v;
                    else
                        v = UnshiftValue (v, key);
                    LittleEndian.Pack (v, buffer, pos);
                }
            }
        }

        static uint UnshiftValue (uint val, uint key)
        {
            var inverse = new int[32];
            int shift = 0;
            for (int i = 0; i < 32; ++i)
            {
                shift += (int)key;
                inverse[shift & 31] = i;
            }
            uint result = 0;
            for (int i = 0; i < 32; ++i)
                result |= ((val >> i) & 1) << inverse[i];
            return result;
        }

        #endregion

        internal static unsafe void Decrypt (byte[] buffer, int offset, int length, byte[] routine)
        {
            if (null == buffer)
                throw new ArgumentNullException ("buffer", "Buffer cannot be null.");
            if (offset < 0)
                throw new ArgumentOutOfRangeException ("offset", "Buffer offset should be non-negative.");
            if (buffer.Length - offset < length)
                throw new ArgumentException ("Buffer offset and length are out of bounds.");
            fixed (byte* data8 = &buffer[offset])
            {
                uint* data32 = (uint*)data8;
                int length32 = length / 4;
                int key_index = routine.Length;
                for (int i = 7; i >= 0; --i)
                {
                    key_index -= 4;
                    uint key = LittleEndian.ToUInt32 (routine, key_index);
                    switch (routine[i])
                    {
                    case 1:
                        for (int j = 0; j < length32; ++j)
                            data32[j] ^= key;
                        break;
                    case 2:
                        for (int j = 0; j < length32; ++j)
                        {
                            uint v = data32[j];
                            data32[j] = v ^ key;
                            key = v;
                        }
                        break;
                    case 4:
                        for (int j = 0; j < length32; ++j)
                            data32[j] = ShiftValue (data32[j], key);
                        break;
                    case 8:
                        InitTable (buffer, offset, length, key);
                        break;
                    }
                }
            }
        }

        static uint ShiftValue (uint val, uint key)
        {
            int shift = 0;
            uint result = 0;
            for (int i = 0; i < 32; ++i)
            {
                shift += (int)key;
                result |= ((val >> i) & 1) << shift;
            }
            return result;
        }

        static void InitTable (byte[] buffer, int offset, int length, uint key)
        {
            var table = new byte[length];
            int x = 0;
            for (int i = 0; i < length; ++i)
            {
                x = (int)((x + (long)key) % length);
                table[x] = buffer[offset+i];
            }
            Buffer.BlockCopy (table, 0, buffer, offset, length);
        }
    }

    internal class EmEntry : PackedEntry
    {
        public int LzssFrameSize;
        public int LzssInitPos;
        public int SubType;
    }

    internal class EmeArchive : ArcFile
    {
        public readonly byte[] Key;

        public EmeArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir, byte[] key)
            : base (arc, impl, dir)
        {
            Key = key;
        }
    }
}
