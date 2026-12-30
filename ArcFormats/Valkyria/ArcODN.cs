//! \file       ArcODN.cs
//! \date       Thu Nov 24 05:30:12 2016
//! \brief      Valkyria resource archive.
//
// Copyright (C) 2016 by morkt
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
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameRes.Formats.Strings;
using GameRes.Utility;

namespace GameRes.Formats.Valkyria
{
    internal class ValkScheme
    {
        public string   ExeName;
        public string   Title;
        public int      ImageDim;
    }

    internal class OdnArchive : ArcFile
    {
        public readonly ValkScheme Scheme;

        public OdnArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir, ValkScheme scheme)
            : base (arc, impl, dir)
        {
            Scheme = scheme;
        }
    }

    internal class OdnEntry : Entry
    {
        public bool IsEncrypted;
    }

    public enum OdnVersion
    {
        /// <summary>Plain index with relative offsets, "END_" terminator, scripts encrypted.</summary>
        V1,
        /// <summary>Plain index with relative offsets, "ffff" terminator, scripts not encrypted.</summary>
        V1PlainScripts,
        /// <summary>Plain index with absolute offsets, 0x10-byte records.</summary>
        V2,
        /// <summary>Plain index with absolute offsets, 0x18-byte records.</summary>
        V2Wide,
        /// <summary>Obfuscated index with relative offsets.</summary>
        V3,
    }

    public class OdnOptions : ResourceOptions
    {
        public OdnVersion Version { get; set; }
    }

    [Export(typeof(ArchiveFormat))]
    sealed public class OdnOpener : ArchiveFormat
    {
        public override string         Tag { get { return "ODN"; } }
        public override string Description { get { return "Valkyria resource archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        public OdnOpener ()
        {
            Settings = new[] { AudioSampleRate };
            Extensions = RequiredExtensions;
        }

        static string[] RequiredExtensions = new[] { "odn", "dat", "pni" };

        FixedSetSetting AudioSampleRate = new FixedSetSetting (Properties.Settings.Default) {
            Name = "ODNAudioSampleRate",
            Text = arcStrings.ODNAudioSampleRate,
            ValuesSet = new[] { 22050u, 44100u },
        };

        public override ArcFile TryOpen (ArcView file)
        {
            if (!file.Name.HasAnyOfExtensions (RequiredExtensions))
                return null;
            var reader = new OdnIndexReader (file);
            var dir = reader.ReadIndex();
            if (null == dir)
                return null;
            return new ArcFile (file, this, dir);
        }

        internal static readonly Regex Image24NameRe = new Regex ("^(?:back|phii|psss)");
        internal static readonly Regex Image32NameRe = new Regex ("^(?:data|codn|cccc|fund|puni|wind)");
        internal static readonly Regex ScriptNameRe  = new Regex ("^(?:scrp|menu|sysm)");
        internal static readonly Regex AudioNameRe   = new Regex ("^hime");

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var oent = entry as OdnEntry;
            if (oent != null && oent.IsEncrypted)
            {
                byte key = (byte)~entry.Offset;
                var data = arc.File.View.ReadBytes (entry.Offset, entry.Size);
                Decrypt (data, data.Length, key);
                return new BinMemoryStream (data);
            }
            if (AudioNameRe.IsMatch (entry.Name))
            {
                using (var wav = new MemoryStream (0x2C))
                {
                    var format = new WaveFormat {
                        FormatTag = 1,
                        Channels = 1,
                        SamplesPerSecond = AudioSampleRate.Get<uint>(),
                        BlockAlign = 2,
                        BitsPerSample = 16,
                    };
                    format.SetBPS();
                    WaveAudio.WriteRiffHeader (wav, format, entry.Size);
                    var header = wav.ToArray();
                    var data = arc.File.CreateStream (entry.Offset, entry.Size);
                    return new PrefixStream (header, data);
                }
            }
            var input = arc.File.CreateStream (entry.Offset, entry.Size);
            if (0x5E6A6A42 == input.Signature)
            {
                return new XoredStream (input, 0xD);
            }
            return input;
        }

        public override IImageDecoder OpenImage (ArcFile arc, Entry entry)
        {
            using (var input = arc.File.CreateStream (entry.Offset, entry.Size))
            {
                int pixel_size;
                if (Image24NameRe.IsMatch (entry.Name))
                    pixel_size = 3;
                else
                    pixel_size = 4;
                var output = new MemoryStream ((int)entry.Size);
                try
                {
                    UnpackImage (input, output, pixel_size);
                    if (entry.Name.StartsWith ("wind") && output.Length == 1024 * 256 * pixel_size)
                    {
                        var info = new ImageMetaData { Width = 1024, Height = 256, BPP = pixel_size * 8 };
                        return new OdnImageDecoder (output, info);
                    }
                    return CreateImageDecoder (output, pixel_size);
                }
                catch { /* try different pixel size */ }
                try
                {
                    pixel_size ^= 7;
                    input.Position = 0;
                    output.SetLength (0);
                    UnpackImage (input, output, pixel_size);
                    return CreateImageDecoder (output, pixel_size);
                }
                catch
                {
                    output.Dispose();
                    throw;
                }
            }
        }

        #region Archive creation

        public override ResourceOptions GetDefaultOptions ()
        {
            return new OdnOptions { Version = OdnVersion.V3 };
        }

        public override ResourceOptions GetOptions (object widget)
        {
            var w = widget as GUI.CreateODNWidget;
            if (null == w)
                return GetDefaultOptions();
            return new OdnOptions { Version = w.Version };
        }

        public override object GetCreationWidget ()
        {
            return new GUI.CreateODNWidget();
        }

        /// <summary>
        /// Entry data is stored the way the reader expects it: scripts are encrypted (except in
        /// V1PlainScripts), images are RLE-packed bottom-up, "hime" audio is headerless PCM, Ogg
        /// streams are XORed with 0x0D. Anything else is stored as is.
        /// </summary>
        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var version = GetOptions<OdnOptions> (options).Version;
            bool encrypt_scripts = version != OdnVersion.V1PlainScripts;
            var entries = list.ToList();
            var names = new List<string> (entries.Count);
            var used_names = new HashSet<string>();
            bool is_v2 = OdnVersion.V2 == version || OdnVersion.V2Wide == version;
            foreach (var entry in entries)
            {
                string name = Path.GetFileNameWithoutExtension (entry.Name);
                if (0 == name.Length || name.Length > 8 || !name.All (c => c > 0x20 && c < 0x7F))
                    throw new InvalidFileName (entry.Name, "Entry name must be 1-8 printable ASCII characters.");
                if (is_v2 && name.Length != 8)
                    throw new InvalidFileName (entry.Name, "V2 index requires 8-character entry names.");
                if (!used_names.Add (name))
                    throw new InvalidFileName (entry.Name, "Duplicate entry name.");
                names.Add (name);
            }
            if (0 == entries.Count)
                throw new InvalidFormatException ("Archive must contain at least one entry.");
            if (is_v2 && names.Count > 1 && names[0].Substring (0, 4) != names[1].Substring (0, 4))
                throw new InvalidFileName (entries[1].Name,
                    "V2 index is detected by the first two entries sharing the same 4-character prefix.");

            long start = output.Position;
            int index_size = IndexSize (version, entries.Count);
            output.Write (new byte[index_size], 0, index_size);
            var offsets = new uint[entries.Count];
            for (int i = 0; i < entries.Count; ++i)
            {
                if (null != callback)
                    callback (i, entries[i], arcStrings.MsgAddingFile);
                long offset = output.Position - start;
                if (offset > uint.MaxValue)
                    throw new FileSizeException();
                offsets[i] = (uint)(offset - index_size);
                WriteEntry (output, entries[i].Name, names[i], (byte)~offset, encrypt_scripts);
            }
            long end = output.Position;
            if (end - start > uint.MaxValue)
                throw new FileSizeException();

            if (null != callback)
                callback (entries.Count, null, arcStrings.MsgWritingIndex);
            var index = BuildIndex (version, names, offsets, (uint)(end - start));
            output.Position = start;
            output.Write (index, 0, index.Length);
            output.Position = end;
        }

        internal static int IndexSize (OdnVersion version, int count)
        {
            return (count + 1) * (OdnVersion.V2Wide == version ? 0x18 : 0x10);
        }

        /// <param name="offsets">entry offsets relative to the end of the index</param>
        /// <param name="total_size">archive size, used as the end marker of V2 index</param>
        internal static byte[] BuildIndex (OdnVersion version, IList<string> names, IList<uint> offsets,
                                           uint total_size)
        {
            int count = names.Count;
            int record_size = OdnVersion.V2Wide == version ? 0x18 : 0x10;
            int index_size = (count + 1) * record_size;
            var index = new byte[index_size];
            byte key = 0xFF;
            var record = new byte[record_size];
            for (int i = 0; i <= count; ++i)
            {
                Array.Clear (record, 0, record.Length);
                string name;
                uint offset;
                if (i < count)
                {
                    name = names[i];
                    offset = offsets[i];
                    if (OdnVersion.V2 == version || OdnVersion.V2Wide == version)
                        offset += (uint)index_size;
                }
                else switch (version)
                {
                case OdnVersion.V2:
                case OdnVersion.V2Wide:
                    name = names[0].Substring (0, 4) + "ffff";
                    offset = total_size;
                    break;
                case OdnVersion.V1:
                    name = "END_ffff";
                    offset = 0xFFFFFFFFu;
                    break;
                default:
                    name = "ffffffff";
                    offset = 0xFFFFFFFFu;
                    break;
                }
                Encoding.ASCII.GetBytes (name, 0, name.Length, record, 0);
                Encoding.ASCII.GetBytes (offset.ToString ("x8"), 0, 8, record, 8);
                if (OdnVersion.V3 == version)
                    key = Decrypt (record, record.Length, key);
                Buffer.BlockCopy (record, 0, index, i * record_size, record_size);
            }
            return index;
        }

        void WriteEntry (Stream output, string path, string name, byte key, bool encrypt_scripts)
        {
            byte[] data = null;
            if (ScriptNameRe.IsMatch (name))
            {
                data = File.ReadAllBytes (path);
                if (encrypt_scripts)
                    Decrypt (data, data.Length, key);
            }
            else if (AudioNameRe.IsMatch (name))
            {
                data = StripWavHeader (File.ReadAllBytes (path));
            }
            else if (Image24NameRe.IsMatch (name))
            {
                data = PackImageFile (path, name, 3);
            }
            else if (Image32NameRe.IsMatch (name))
            {
                data = PackImageFile (path, name, 4);
            }
            if (data != null)
                output.Write (data, 0, data.Length);
            else
                CopyRaw (output, path);
        }

        static void CopyRaw (Stream output, string path)
        {
            using (var input = File.OpenRead (path))
            {
                var buffer = new byte[0x10000];
                int n = input.Read (buffer, 0, buffer.Length);
                bool ogg = n >= 4 && 'O' == buffer[0] && 'g' == buffer[1] && 'g' == buffer[2] && 'S' == buffer[3];
                while (n > 0)
                {
                    if (ogg)
                        for (int i = 0; i < n; ++i)
                            buffer[i] ^= 0xD;
                    output.Write (buffer, 0, n);
                    n = input.Read (buffer, 0, buffer.Length);
                }
            }
        }

        static byte[] StripWavHeader (byte[] file)
        {
            if (file.Length < 12 || !file.AsciiEqual (0, "RIFF") || !file.AsciiEqual (8, "WAVE"))
                return file;
            int pos = 12;
            while (pos + 8 <= file.Length)
            {
                uint size = file.ToUInt32 (pos+4);
                if (file.AsciiEqual (pos, "data"))
                {
                    int length = (int)Math.Min (size, (uint)(file.Length - pos - 8));
                    var pcm = new byte[length];
                    Buffer.BlockCopy (file, pos+8, pcm, 0, length);
                    return pcm;
                }
                pos += 8 + (int)((size + 1) & ~1u);
            }
            return file;
        }

        /// <summary>Returns null if file is not a recognized image, so that it is stored as is.</summary>
        byte[] PackImageFile (string path, string name, int pixel_size)
        {
            ImageData image;
            using (var input = BinaryStream.FromFile (path))
                image = ImageFormat.Read (input);
            if (null == image)
                return null;
            BitmapSource bitmap = image.Bitmap;
            int width = bitmap.PixelWidth;
            int height = bitmap.PixelHeight;
            bool wind = name.StartsWith ("wind") && 4 == pixel_size && 1024 == width && 256 == height;
            if (!wind && !ImageDimensions.Any (s => s.Width == width && s.Height == height))
                throw new InvalidFormatException (string.Format ("{0}: unsupported image size {1}x{2}", path, width, height));
            var format = 3 == pixel_size ? PixelFormats.Bgr24 : PixelFormats.Bgra32;
            if (bitmap.Format != format)
                bitmap = new FormatConvertedBitmap (bitmap, format, null, 0);
            int stride = width * pixel_size;
            var rows = new byte[stride * height];
            bitmap.CopyPixels (rows, stride, 0);
            var pixels = new byte[rows.Length]; // stored bottom-up
            for (int y = 0; y < height; ++y)
                Buffer.BlockCopy (rows, y * stride, pixels, (height-1-y) * stride, stride);
            return PackImage (pixels, pixel_size);
        }

        /// <summary>Inverse of UnpackImage: control bit set means a big-endian repeat count follows the pixel.</summary>
        internal static byte[] PackImage (byte[] pixels, int pixel_size)
        {
            var output = new MemoryStream();
            var group = new byte[1 + 8 * (pixel_size + 2)];
            int used = 1, bit = 0, pos = 0;
            while (pos < pixels.Length)
            {
                int run = 1;
                while (run < 0x10000 && pos + (run+1) * pixel_size <= pixels.Length
                       && SamePixel (pixels, pos, pos + run * pixel_size, pixel_size))
                    ++run;
                Buffer.BlockCopy (pixels, pos, group, used, pixel_size);
                used += pixel_size;
                if (run > 1)
                {
                    group[0] |= (byte)(1 << bit);
                    group[used++] = (byte)((run-1) >> 8);
                    group[used++] = (byte)(run-1);
                }
                pos += run * pixel_size;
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

        static bool SamePixel (byte[] data, int a, int b, int size)
        {
            for (int i = 0; i < size; ++i)
                if (data[a+i] != data[b+i])
                    return false;
            return true;
        }

        #endregion

        internal static byte Decrypt (byte[] data, int size, byte key)
        {
            for (int i = 0; i < size; ++i)
                data[i] ^= key--;
            return key;
        }

        static readonly Size[] ImageDimensions = new Size[]
        {
            new Size (1024, 768),
            new Size (1024, 512),
            new Size (800, 600),
            new Size (640, 480),
            new Size (512, 512),
            new Size (400, 600),
            new Size (400, 200),
        };

        void UnpackImage (IBinaryStream input, Stream output, int pixel_size)
        {
            var max_output_size = ImageDimensions[0].Width * ImageDimensions[0].Height * pixel_size;
            var pixel = new byte[pixel_size];
            int ctl = 1;
            for (;;)
            {
                if (1 == ctl)
                {
                    ctl = input.ReadByte();
                    if (-1 == ctl)
                        break;
                    ctl |= 0x100;
                }
                if (pixel.Length != input.Read (pixel, 0, pixel.Length))
                    break;
                int count = 0;
                if (0 != (ctl & 1))
                    count = Binary.BigEndian (input.ReadUInt16());
                for (int i = 0; i <= count; ++i)
                    output.Write (pixel, 0, pixel.Length);
                if (output.Length > max_output_size)
                    throw new InvalidFormatException();
                ctl >>= 1;
            }
            output.Position = 0;
        }

        IImageDecoder CreateImageDecoder (Stream image, int pixel_size)
        {
            var size = ImageDimensions.First (s => s.Width * s.Height * pixel_size == image.Length);
            var info = new ImageMetaData {
                Width = (uint)size.Width,
                Height = (uint)size.Height,
                BPP = pixel_size * 8,
            };
            return new OdnImageDecoder (image, info);
        }
    }

    internal sealed class OdnIndexReader
    {
        ArcView     m_file;
        byte[]      m_entry_buf = new byte[0x20];
        List<Entry> m_dir = new List<Entry>();
        Encoding    m_enc;
        bool        m_scripts_encrypted = true;

        public OdnIndexReader (ArcView file)
        {
            m_file = file;
            m_enc = Encoding.ASCII.WithFatalFallback();
        }

        public List<Entry> ReadIndex ()
        {
            m_file.View.Read (0, m_entry_buf, 0, 0x1C);
            if (m_entry_buf.AsciiEqual (8, "00000000"))
            {
                ReadV1();
            }
            else if (m_entry_buf.IsAsciiVisible (0, 0x10))
            {
                var name = m_enc.GetString (m_entry_buf, 0, 4);
                if (m_entry_buf.AsciiEqual (0x10, name))
                    ReadV2 (0x10);
                else if (m_entry_buf.AsciiEqual (0x18, name))
                    ReadV2 (0x18);
            }
            else
            {
                var key = OdnOpener.Decrypt (m_entry_buf, 0x10, 0xFF);
                if (m_entry_buf.AsciiEqual (8, "00000000"))
                    ReadEncrypted (key);
            }
            if (0 == m_dir.Count)
                return null;
            FixupDir();
            return m_dir;
        }

        void ReadV1 ()
        {
            uint index_offset = 0;
            for (;;)
            {
                if (0x10 != m_file.View.Read (index_offset, m_entry_buf, 0, 0x10))
                    throw new InvalidFormatException();
                index_offset += 0x10;
                if (m_entry_buf.AsciiEqual (0, "END_ffffffffffff"))
                    break;
                else if (m_entry_buf.AsciiEqual (0, "ffffffffffffffff"))
                {
                    m_scripts_encrypted = false;
                    break;
                }
                else if (m_entry_buf.AsciiEqual (0, "HIME_END"))
                {
                    index_offset += 8;
                    break;
                }
                var name = m_enc.GetString (m_entry_buf, 0, 8);
                var offset = m_enc.GetString (m_entry_buf, 8, 8);
                var entry = new OdnEntry { Name = name, Offset = Convert.ToUInt32 (offset, 16) };
                m_dir.Add (entry);
            }
            foreach (OdnEntry entry in m_dir)
                entry.Offset += index_offset;
            if (m_dir.Any() && m_dir[m_dir.Count-1].Offset == m_file.MaxOffset)
                m_dir.RemoveAt (m_dir.Count-1);
        }

        void ReadV2 (uint record_size)
        {
            uint index_offset = 0;
            var first_offset_str = m_enc.GetString (m_entry_buf, 8, 8);
            uint first_offset = Convert.ToUInt32 (first_offset_str, 16);
            while (index_offset < first_offset)
            {
                var offset_str = m_enc.GetString (m_entry_buf, 8, 8);
                var offset = Convert.ToUInt32 (offset_str, 16);
                if (m_file.MaxOffset == offset)
                    break;
                var name = m_enc.GetString (m_entry_buf, 0, 8);
                var entry = new OdnEntry { Name = name, Offset = offset };
                m_dir.Add (entry);
                index_offset += record_size;
                if (record_size != m_file.View.Read (index_offset, m_entry_buf, 0, record_size))
                    throw new InvalidFormatException();
            }
        }

        void ReadEncrypted (byte key)
        {
            uint index_offset = 0;
            for (;;)
            {
                index_offset += 0x10;
                if (m_entry_buf.AsciiEqual (0, "ffffffffffffffff"))
                    break;
                var name = m_enc.GetString (m_entry_buf, 0, 8);
                var offset = m_enc.GetString (m_entry_buf, 8, 8);
                var entry = new OdnEntry { Name = name, Offset = Convert.ToUInt32 (offset, 16) };
                m_dir.Add (entry);
                if (0x10 != m_file.View.Read (index_offset, m_entry_buf, 0, 0x10))
                    throw new InvalidFormatException();
                key = OdnOpener.Decrypt (m_entry_buf, 0x10, key);
            }
            foreach (var entry in m_dir)
                entry.Offset += index_offset;
        }

        void FixupDir ()
        {
            for (int i = 0; i < m_dir.Count; ++i)
            {
                var entry = (OdnEntry)m_dir[i];

                long next_offset = i+1 < m_dir.Count ? m_dir[i+1].Offset : m_file.MaxOffset;
                entry.Size = (uint)(next_offset - entry.Offset);

                if (OdnOpener.Image24NameRe.IsMatch (entry.Name))
                {
                    entry.Type = "image";
                }
                else if (OdnOpener.ScriptNameRe.IsMatch (entry.Name))
                {
                    entry.Type = "script";
                    entry.IsEncrypted = m_scripts_encrypted;
                }
                else if (OdnOpener.AudioNameRe.IsMatch (entry.Name))
                {
                    entry.Type = "audio";
                }
                else if (entry.Size > 4)
                {
                    var signature = m_file.View.ReadUInt32 (entry.Offset);
                    IResource res = null;
                    if (0x5E6A6A42 == signature)
                        res = OggAudio.Instance;
                    else if (AudioFormat.Wav.Signature == signature)
                        res = AudioFormat.Wav;
                    else
                        res = AutoEntry.DetectFileType (signature);
                    if (res != null)
                        entry.ChangeType (res);
                    else if (OdnOpener.Image32NameRe.IsMatch (entry.Name))
                        entry.Type = "image";
                }
            }
        }
    }

    internal sealed class IniReader : IDisposable
    {
        IBinaryStream   m_ini;

        public IniReader (string ini_name)
        {
            m_ini = VFS.OpenBinaryStream (ini_name);
        }

        public ValkScheme ReadScheme ()
        {
            m_ini.Position = 0;
            var exe_name = ReadString();
            var title = ReadString();
            return new ValkScheme
            {
                ExeName = exe_name,
                Title = title,
                ImageDim = m_ini.ReadByte(),
            };
        }

        string ReadString ()
        {
            var len_str = m_ini.ReadCString (4);
            int length = Convert.ToInt32 (len_str);
            var buf = m_ini.ReadBytes (length);
            if (buf.Length != length)
                throw new InvalidFormatException();
            for (int i = 0; i < length; ++i)
                buf[i] ^= 0xD1;
            return Encodings.cp932.GetString (buf);
        }

        #region IDisposable Members
        bool _disposed = false;
        public void Dispose ()
        {
            if (!_disposed)
            {
                m_ini.Dispose();
                _disposed = true;
            }
        }
        #endregion
    }

    internal sealed class OdnImageDecoder : IImageDecoder
    {
        ImageData       m_data;

        public ImageFormat SourceFormat { get { return null; } }
        public Stream            Source { get; private set; }
        public ImageMetaData       Info { get; private set; }
        public PixelFormat       Format { get; private set; }
        public ImageData          Image
        {
            get
            {
                if (null == m_data)
                {
                    int stride = (int)Info.Width * Info.BPP / 8;
                    var pixels = new byte[stride * (int)Info.Height];
                    Source.Read (pixels, 0, pixels.Length);
                    m_data = ImageData.CreateFlipped (Info, Format, null, pixels, stride);
                }
                return m_data;
            }
        }

        public OdnImageDecoder (Stream input, ImageMetaData info)
        {
            Source = input;
            Info = info;
            if (32 == info.BPP)
                Format = PixelFormats.Bgra32;
            else
                Format = PixelFormats.Bgr24;
        }

        bool _disposed = false;
        public void Dispose ()
        {
            if (!_disposed)
            {
                Source.Dispose();
                _disposed = true;
            }
        }
    }
}
