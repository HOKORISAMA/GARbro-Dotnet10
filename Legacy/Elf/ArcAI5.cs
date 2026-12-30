//! \file       ArcAI5.cs
//! \date       2026 Dec 30
//! \brief      AI5 engine resource archive (PC-98).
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
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;

namespace GameRes.Formats.Elf
{
    [Export(typeof(ArchiveFormat))]
    public class Ai5Pc98Opener : ArchiveFormat
    {
        public override string         Tag => "ARC/AI5/PC98";
        public override string Description => "AI5 engine resource archive (PC-98)";
        public override uint     Signature => 0;
        public override bool  IsHierarchic => false;
        public override bool      CanWrite => false;

        const int EntrySize = 20;
        const int NameSize  = 13;

        public override ArcFile TryOpen (ArcView file)
        {
            if (file.MaxOffset < 4 + EntrySize)
                return null;
            int count = file.View.ReadUInt16 (0);
            if (!IsSaneCount (count))
                return null;
            long data_offset = 4 + count * EntrySize;
            if (data_offset >= file.MaxOffset)
                return null;
            ushort key = file.View.ReadUInt16 (2);
            int shift = key & 7;
            byte xor = (byte)(key >> 8);

            // decrypt and validate one record at a time, so that foreign files are rejected early.
            var record = new byte[EntrySize];
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                if (file.View.Read (4 + i * EntrySize, record, 0, EntrySize) != EntrySize)
                    return null;
                for (int j = 0; j < EntrySize; ++j)
                    record[j] = (byte)(Binary.RotByteL (record[j], shift) ^ xor++);
                var name = Binary.GetCString (record, 0, NameSize);
                if (!IsValidName (name))
                    return null;
                var entry = Create<Entry> (name);
                entry.Offset = data_offset + record.ToUInt32 (0xE);
                entry.Size   = record.ToUInt16 (0x12);
                if (!entry.CheckPlacement (file.MaxOffset))
                    return null;
                dir.Add (entry);
            }
            return new ArcFile (file, this, dir);
        }

        /// <summary>
        /// Open entry, unpacking LZSS data marked by a leading 'P' byte.
        /// </summary>
        /// <remarks>
        /// The GUI previews images on a worker thread and other files on the UI thread, so this
        /// method runs concurrently while the user scrolls.  It must not read through
        /// <c>arc.File.View</c>: that window is shared and remaps itself on demand, which can
        /// unmap memory under the other thread and kill the process with an access violation.
        /// Each stream created below owns a private view of the file.
        /// </remarks>
        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var input = arc.File.CreateStream (entry.Offset, entry.Size, entry.Name);
            if (entry.Size < 2 || input.PeekByte() != 'P')
                return input;
            using (input)
            {
                input.Position = 1; // skip the marker
                var data = LzssUnpack (input, (int)entry.Size-1);
                return new BinMemoryStream (data.GetBuffer(), 0, (int)data.Length, entry.Name);
            }
        }

        static bool IsValidName (string name)
        {
            if (0 == name.Length)
                return false;
            foreach (var c in name)
            {
                if (c < 0x20 || "\"*/:<>?\\|".IndexOf (c) != -1)
                    return false;
            }
            return true;
        }

        static MemoryStream LzssUnpack (Stream input, int packed_size)
        {
            var frame = new byte[0x800];
            for (int i = 0; i < frame.Length; ++i)
                frame[i] = 0x20;
            int frame_pos = 0x7EF;
            using (var bits = new MsbBitStream (input, true))
            {
                // typical data expands less than 4 times
                var output = new MemoryStream (packed_size * 4);
                for (;;)
                {
                    int ctl = bits.GetNextBit();
                    if (-1 == ctl)
                        break;
                    if (ctl != 0)
                    {
                        int b = bits.GetBits (8);
                        if (-1 == b)
                            break;
                        output.WriteByte ((byte)b);
                        frame[frame_pos++ & 0x7FF] = (byte)b;
                    }
                    else
                    {
                        int offset = bits.GetBits (11);
                        int count  = bits.GetBits (4);
                        if (-1 == offset || -1 == count)
                            break;
                        for (count += 2; count > 0; --count)
                        {
                            byte b = frame[offset++ & 0x7FF];
                            output.WriteByte (b);
                            frame[frame_pos++ & 0x7FF] = b;
                        }
                    }
                }
                output.Position = 0;
                return output;
            }
        }
    }
}