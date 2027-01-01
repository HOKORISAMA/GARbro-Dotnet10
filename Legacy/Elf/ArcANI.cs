//! \file       ArcANI.cs
//! \date       2026 Dec 30
//! \brief      Elf AI engine animation container (PC-98).
//

using GameRes.Utility;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;

namespace GameRes.Formats.Elf
{
    /// <summary>
    /// Sequence of PIC frames, optionally followed by sound/rhythm data.
    /// </summary>
    /// <remarks>
    /// Layout: frame count N (byte), then N+2 little-endian words: end of the frame data,
    /// N frame offsets and one word of unknown meaning.
    /// </remarks>
    [Export(typeof(ArchiveFormat))]
    public class AniAiOpener : ArchiveFormat
    {
        public override string         Tag => "ANI/AI";
        public override string Description => "Elf AI engine animation (PC-98)";
        public override uint     Signature => 0;
        public override bool  IsHierarchic => false;
        public override bool      CanWrite => false;

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasExtension (".ANI") || file.MaxOffset > ushort.MaxValue * 2)
                return null;
            int count = file.View.ReadByte (0);
            if (0 == count)
                return null;
            uint table_size = (uint)(1 + (count + 2) * 2);
            if (table_size >= file.MaxOffset)
                return null;
            uint frames_end = file.View.ReadUInt16 (1);
            if (frames_end > file.MaxOffset)
                return null;

            var base_name = Path.GetFileNameWithoutExtension (file.Name);
            var dir = new List<Entry> (count + 1);
            uint offset = file.View.ReadUInt16 (3);
            for (int i = 0; i < count; ++i)
            {
                uint next = i+1 < count ? file.View.ReadUInt16 (5 + i*2) : frames_end;
                if (offset < table_size || next <= offset || next > frames_end)
                    return null;
                var entry = Create<Entry> (string.Format ("{0}_{1:D2}.PIC", base_name, i));
                entry.Offset = offset;
                entry.Size   = next - offset;
                dir.Add (entry);
                offset = next;
            }
            if (frames_end < file.MaxOffset)
            {
                var sound = Create<Entry> (base_name + ".SND");
                sound.Offset = frames_end;
                sound.Size   = (uint)(file.MaxOffset - frames_end);
                dir.Add (sound);
            }
            return new ArcFile (file, this, dir);
        }
    }
}
