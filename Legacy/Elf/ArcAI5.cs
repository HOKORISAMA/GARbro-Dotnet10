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
            int count = file.View.ReadUInt16 (0);
            if (!IsSaneCount (count))
                return null;
            int index_size = count * EntrySize;
            long data_offset = 4 + index_size;
            if (data_offset >= file.MaxOffset)
                return null;
            var index = file.View.ReadBytes (4, (uint)index_size);
            DecryptIndex (index, file.View.ReadUInt16 (2));

            int pos = 0;
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                var name = Binary.GetCString (index, pos, NameSize);
                if (!IsValidName (name))
                    return null;
                var entry = Create<Entry> (name);
                entry.Offset = data_offset + index.ToUInt32 (pos+0xE);
                entry.Size   = index.ToUInt16 (pos+0x12);
                if (!entry.CheckPlacement (file.MaxOffset))
                    return null;
                dir.Add (entry);
                pos += EntrySize;
            }
            return new ArcFile (file, this, dir);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            if (entry.Size < 2 || arc.File.View.ReadByte (entry.Offset) != 0x50)
                return base.OpenEntry (arc, entry);
            using (var input = arc.File.CreateStream (entry.Offset+1, entry.Size-1))
            {
                var data = LzssUnpack (input);
                return new BinMemoryStream (data, entry.Name);
            }
        }

        static void DecryptIndex (byte[] index, ushort key)
        {
            int shift = key & 7;
            byte xor = (byte)(key >> 8);
            for (int i = 0; i < index.Length; ++i)
            {
                index[i] = (byte)(Binary.RotByteL (index[i], shift) ^ xor++);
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

        static byte[] LzssUnpack (Stream input)
        {
            var frame = new byte[0x800];
            for (int i = 0; i < frame.Length; ++i)
                frame[i] = 0x20;
            int frame_pos = 0x7EF;
            using (var bits = new MsbBitStream (input, true))
            using (var output = new MemoryStream())
            {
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
                return output.ToArray();
            }
        }
    }
}
