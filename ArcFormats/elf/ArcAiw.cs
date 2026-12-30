//! \file       ArcAiw.cs
//! \brief      elf AIWEngine resource archives.
//

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using GameRes.Formats.Strings;
using GameRes.Utility;

namespace GameRes.Formats.Elf
{
    [Export(typeof(ArchiveFormat))]
    public class AiwArcOpener : ArchiveFormat
    {
        public override string         Tag { get { return "ARC/AIW"; } }
        public override string Description { get { return "AIWEngine resource archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        const int NameLength = 0x10;
        const int RecordSize = NameLength + 8;

        public AiwArcOpener ()
        {
            Extensions = new string[] { "arc" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasExtension (".arc"))
                return null;
            int count = file.View.ReadInt32 (0);
            if (!IsSaneCount (count))
                return null;
            long data_offset = 4 + (long)count * RecordSize;
            if (data_offset > file.MaxOffset)
                return null;

            uint index_offset = 4;
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                var name = file.View.ReadString (index_offset, NameLength);
                if (!IsValidEntryName (name) || name.Any (c => c < 0x20))
                    return null;
                var entry = FormatCatalog.Instance.Create<Entry> (name);
                entry.Offset = file.View.ReadUInt32 (index_offset+NameLength);
                entry.Size   = file.View.ReadUInt32 (index_offset+NameLength+4);
                if (entry.Offset < data_offset || !entry.CheckPlacement (file.MaxOffset))
                    return null;
                dir.Add (entry);
                index_offset += RecordSize;
            }
            return new ArcFile (file, this, dir);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            if (!entry.Name.HasExtension (".mes"))
                return base.OpenEntry (arc, entry);
            var data = arc.File.View.ReadBytes (entry.Offset, entry.Size);
            return new BinMemoryStream (AiwLzss.Unpack (data), entry.Name);
        }

        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var encoding = Encodings.cp932.WithFatalFallback();
            var entries = list.ToList();
            var names = new List<byte[]> (entries.Count);
            foreach (var entry in entries)
            {
                var raw_name = encoding.GetBytes (entry.Name.Replace ('\\', '/'));
                if (raw_name.Length > NameLength)
                    throw new InvalidFileName (entry.Name, arcStrings.MsgFileNameTooLong);
                Array.Resize (ref raw_name, NameLength);
                names.Add (raw_name);
            }
            if (null != callback)
                callback (entries.Count+1, null, null);

            int callback_count = 0;
            long data_offset = 4 + (long)entries.Count * RecordSize;
            output.Position = data_offset;
            foreach (var entry in entries)
            {
                if (null != callback)
                    callback (callback_count++, entry, arcStrings.MsgAddingFile);
                var data = File.ReadAllBytes (entry.Name);
                if (entry.Name.HasExtension (".mes"))
                    data = AiwLzss.Pack (data);
                if (data_offset + data.Length > uint.MaxValue)
                    throw new FileSizeException();
                entry.Offset = data_offset;
                entry.Size = (uint)data.Length;
                output.Write (data, 0, data.Length);
                data_offset += data.Length;
            }
            if (null != callback)
                callback (callback_count++, null, arcStrings.MsgWritingIndex);

            output.Position = 0;
            using (var index = new BinaryWriter (output, encoding, true))
            {
                index.Write (entries.Count);
                for (int i = 0; i < entries.Count; ++i)
                {
                    index.Write (names[i]);
                    index.Write ((uint)entries[i].Offset);
                    index.Write ((uint)entries[i].Size);
                }
            }
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class AiwAwdOpener : ArchiveFormat
    {
        public override string         Tag { get { return "AWD/AIW"; } }
        public override string Description { get { return "AIWEngine audio archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return false; } }

        const int NameLength = 0x12;
        const int RecordSize = 0x26;

        public AiwAwdOpener ()
        {
            Extensions = new string[] { "awd" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasExtension (".awd"))
                return null;
            int count = file.View.ReadInt32 (0);
            if (!IsSaneCount (count))
                return null;
            long data_offset = 4 + (long)count * RecordSize;
            if (data_offset > file.MaxOffset)
                return null;

            // voice bank holds MP3 streams under .wav names, other banks hold raw PCM
            bool is_voice = Path.GetFileNameWithoutExtension (file.Name)
                                .Equals ("voice", StringComparison.OrdinalIgnoreCase);
            uint index_offset = 4;
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                var name = file.View.ReadString (index_offset, NameLength);
                if (!IsValidEntryName (name))
                    return null;
                if (is_voice)
                    name = Path.ChangeExtension (name, "mp3");
                var entry = FormatCatalog.Instance.Create<Entry> (name);
                // +0x1A loop start and +0x1E loop end, in sample frames (start -1: no loop),
                // +0x22 is never read by the game
                entry.Offset = file.View.ReadUInt32 (index_offset+0x12);
                entry.Size   = file.View.ReadUInt32 (index_offset+0x16);
                if (entry.Offset < data_offset || !entry.CheckPlacement (file.MaxOffset))
                    return null;
                dir.Add (entry);
                index_offset += RecordSize;
            }
            return new ArcFile (file, this, dir);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var input = base.OpenEntry (arc, entry);
            if (!entry.Name.HasExtension (".wav"))
                return input;
            return new PrefixStream (WaveHeader (entry.Size), input);
        }

        // bgm/se/sysse entries are headerless PCM, 22050Hz 16-bit stereo
        static byte[] WaveHeader (uint pcm_size)
        {
            using (var mem = new MemoryStream (44))
            using (var header = new BinaryWriter (mem))
            {
                header.Write (0x46464952u);     // 'RIFF'
                header.Write (36 + pcm_size);
                header.Write (0x45564157u);     // 'WAVE'
                header.Write (0x20746D66u);     // 'fmt '
                header.Write (16);
                header.Write ((ushort)1);       // PCM
                header.Write ((ushort)2);       // channels
                header.Write (22050);
                header.Write (22050 * 4);
                header.Write ((ushort)4);       // block align
                header.Write ((ushort)16);      // bits per sample
                header.Write (0x61746164u);     // 'data'
                header.Write (pcm_size);
                header.Flush();
                return mem.ToArray();
            }
        }
    }

    /// <summary>
    /// Bit-oriented LZSS: flag 1 = 8-bit literal, flag 0 = 12-bit frame position and
    /// 4-bit length. Zero position marks the end of stream.
    /// </summary>
    internal static class AiwLzss
    {
        const int FrameSize = 0x1000;
        const int FrameMask = FrameSize - 1;
        const int MinMatch  = 2;
        const int MaxMatch  = 17;

        public static byte[] Unpack (byte[] input)
        {
            var frame = new byte[FrameSize];
            int frame_pos = 1;
            using (var bits = new MsbBitStream (new MemoryStream (input)))
            using (var output = new MemoryStream())
            {
                for (;;)
                {
                    int flag = bits.GetNextBit();
                    if (-1 == flag)
                        break;
                    if (1 == flag)
                    {
                        int b = bits.GetBits (8);
                        if (-1 == b)
                            break;
                        output.WriteByte ((byte)b);
                        frame[frame_pos++ & FrameMask] = (byte)b;
                        continue;
                    }
                    int offset = bits.GetBits (12);
                    if (offset <= 0)
                        break;
                    int count = bits.GetBits (4);
                    if (-1 == count)
                        break;
                    for (count += MinMatch; count > 0; --count)
                    {
                        byte b = frame[offset++ & FrameMask];
                        output.WriteByte (b);
                        frame[frame_pos++ & FrameMask] = b;
                    }
                }
                return output.ToArray();
            }
        }

        public static byte[] Pack (byte[] data)
        {
            if (0 == data.Length)
                return data;
            using (var output = new MemoryStream())
            {
                var bits = new AiwBitWriter (output);
                var table = new Dictionary<int, List<int>>();
                int pos = 0;
                while (pos < data.Length)
                {
                    int best_length = 0;
                    int best_offset = 0;
                    if (pos + 2 < data.Length)
                    {
                        int key = data[pos] << 16 | data[pos+1] << 8 | data[pos+2];
                        List<int> positions;
                        if (!table.TryGetValue (key, out positions))
                            table[key] = positions = new List<int>();
                        for (int i = positions.Count-1; i >= 0 && best_length < MaxMatch; --i)
                        {
                            int prev = positions[i];
                            if (pos - prev >= FrameSize)
                                continue;
                            int offset = (prev + 1) & FrameMask; // frame position starts at 1
                            if (0 == offset)
                                continue;
                            int length = 0;
                            while (length < MaxMatch && pos + length < data.Length
                                   && data[prev+length] == data[pos+length])
                                ++length;
                            if (length > best_length)
                            {
                                best_length = length;
                                best_offset = offset;
                            }
                        }
                        positions.Add (pos);
                        if (positions.Count > 64)
                            positions.RemoveAt (0);
                    }
                    if (best_length >= MinMatch)
                    {
                        bits.Write (0, 1);
                        bits.Write (best_offset, 12);
                        bits.Write (best_length - MinMatch, 4);
                        pos += best_length;
                    }
                    else
                    {
                        bits.Write (1, 1);
                        bits.Write (data[pos++], 8);
                    }
                }
                bits.Write (0, 13); // end marker
                bits.Flush();
                return output.ToArray();
            }
        }
    }

    internal class AiwBitWriter
    {
        Stream  m_output;
        int     m_bits;
        int     m_count;

        public AiwBitWriter (Stream output)
        {
            m_output = output;
        }

        public void Write (int value, int width)
        {
            while (width-- > 0)
            {
                m_bits = m_bits << 1 | (value >> width & 1);
                if (8 == ++m_count)
                {
                    m_output.WriteByte ((byte)m_bits);
                    m_bits = 0;
                    m_count = 0;
                }
            }
        }

        public void Flush ()
        {
            if (m_count > 0)
                Write (0, 8 - m_count);
        }
    }
}
