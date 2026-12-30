//! \file       ArcMBL.cs
//! \date       Fri Mar 27 23:11:19 2015
//! \brief      Marble Engine archive implementation.
//
// Copyright (C) 2015 by morkt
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
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;
using GameRes.Compression;
using GameRes.Formats.Strings;
using GameRes.Utility;

namespace GameRes.Formats.Marble
{
    public class MblOptions : ResourceOptions
    {
        public string PassPhrase;
        public int    NameLength; // 0 = variable
        public bool   KeepExtensions;
    }

    public class MblArchive : ArcFile
    {
        public readonly byte[] Key;

        public MblArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir, string password)
            : base (arc, impl, dir)
        {
            Key = Encodings.cp932.GetBytes (password);
        }
    }

    [Serializable]
    public class MblScheme : ResourceScheme
    {
        public Dictionary<string, string> KnownKeys;
    }

    /// <summary>Script encryption: XOR with the passphrase, or byte negation if it is empty.</summary>
    internal sealed class MblScriptTransform : ByteTransform
    {
        readonly byte[] m_key;
        int             m_pos;

        public MblScriptTransform (byte[] key)
        {
            m_key = key;
        }

        public override int TransformBlock (byte[] input, int offset, int count, byte[] output, int out_offset)
        {
            for (int i = 0; i < count; ++i)
            {
                byte b = input[offset+i];
                if (0 == m_key.Length)
                    output[out_offset+i] = (byte)-b;
                else
                {
                    output[out_offset+i] = (byte)(b ^ m_key[m_pos]);
                    m_pos = (m_pos + 1) % m_key.Length;
                }
            }
            return count;
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class MblOpener : ArchiveFormat
    {
        public override string         Tag { get { return "MBL"; } }
        public override string Description { get { return "Marble engine resource archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return true; } }

        public MblOpener ()
        {
            Extensions = new string[] { "mbl", "dns" };
        }

        public override ArcFile TryOpen (ArcView file)
        {
            int count = file.View.ReadInt32 (0);
            if (!IsSaneCount (count))
                return null;
            ArcFile arc = null;
            uint filename_len = file.View.ReadUInt32 (4);
            if (filename_len > 0 && filename_len <= 0xff)
                arc = ReadIndex (file, count, filename_len, 8);
            if (null == arc)
                arc = ReadIndex (file, count, 0x10, 4);
            if (null == arc)
                arc = ReadIndex (file, count, 0x38, 4);
            return arc;
        }

        static readonly ResourceInstance<ImageFormat> PrsFormat = new ResourceInstance<ImageFormat> ("PRS");
        static readonly ResourceInstance<ImageFormat> YpFormat  = new ResourceInstance<ImageFormat> ("PRS/YP");

        private ArcFile ReadIndex (ArcView file, int count, uint filename_len, uint index_offset)
        {
            uint index_size = (8u + filename_len) * (uint)count;
            if (index_size > file.View.Reserve (index_offset, index_size))
                return null;
            try
            {
                bool contains_scripts = Path.GetFileNameWithoutExtension (file.Name).EndsWith ("_data", StringComparison.OrdinalIgnoreCase);
                var dir = new List<Entry> (count);
                for (int i = 0; i < count; ++i)
                {
                    string name = file.View.ReadString (index_offset, filename_len);
                    if (0 == name.Length)
                        break;
                    if (filename_len-name.Length > 1)
                    {
                        string ext = file.View.ReadString (index_offset+name.Length+1, filename_len-(uint)name.Length-1);
                        if (0 != ext.Length)
                            name = Path.ChangeExtension (name, ext);
                    }
                    name = name.ToLowerInvariant();
                    index_offset += (uint)filename_len;
                    uint offset = file.View.ReadUInt32 (index_offset);
                    string type = null;
                    if (contains_scripts || name.EndsWith (".s"))
                    {
                        type = "script";
                    }
                    else if (4 == Path.GetExtension (name).Length)
                    {
                        type = FormatCatalog.Instance.GetTypeFromName (name);
                    }
                    Entry entry;
                    if (string.IsNullOrEmpty (type))
                    {
                        entry = new AutoEntry (name, () => {
                            uint signature = file.View.ReadUInt32 (offset);
                            if (0x4259 == (0xFFFF & signature))
                                return PrsFormat.Value;
                            else if (0x5059 == (0xFFFF & signature))
                                return YpFormat.Value;
                            else if (0 != signature)
                                return FormatCatalog.Instance.LookupSignature (signature).FirstOrDefault();
                            else
                                return null;
                        });
                    }
                    else
                    {
                        entry = new Entry { Name = name, Type = type };
                    }
                    entry.Offset = offset;
                    entry.Size = file.View.ReadUInt32 (index_offset+4);
                    if (offset < index_size || !entry.CheckPlacement (file.MaxOffset))
                        return null;
                    dir.Add (entry);
                    index_offset += 8;
                }
                if (0 == dir.Count || (1 == dir.Count && count > 1))
                    return null;
                contains_scripts = contains_scripts || dir.Any (e => e.Name.EndsWith (".s"));
                if (contains_scripts)
                {
                    var password = QueryPassPhrase (file.Name);
                    if (!string.IsNullOrEmpty (password))
                        return new MblArchive (file, this, dir, password);
                }
                return new ArcFile (file, this, dir);
            }
            catch
            {
                return null;
            }
        }

        public static Dictionary<string, string> KnownKeys = new Dictionary<string, string>();

        public override ResourceScheme Scheme
        {
            get { return new MblScheme { KnownKeys = KnownKeys }; }
            set { KnownKeys = ((MblScheme)value).KnownKeys; }
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            if (entry.Type != "script")
                return arc.File.CreateStream (entry.Offset, entry.Size);
            var marc = arc as MblArchive;
            var data = arc.File.View.ReadBytes (entry.Offset, entry.Size);
            if (null == marc || null == marc.Key)
            {
                for (int i = 0; i < data.Length; ++i)
                {
                    data[i] = (byte)-data[i];
                }
            }
            else if (marc.Key.Length > 0)
            {
                for (int i = 0; i < data.Length; ++i)
                {
                    data[i] ^= marc.Key[i % marc.Key.Length];
                }
            }
            return new BinMemoryStream (data, entry.Name);
        }

        string QueryPassPhrase (string arc_name)
        {
            var title = FormatCatalog.Instance.LookupGame (arc_name);
            if (!string.IsNullOrEmpty (title) && KnownKeys.ContainsKey (title))
                return KnownKeys[title];
            var options = Query<MblOptions> (arcStrings.MBLNotice);
            return options.PassPhrase;
        }

        public override ResourceOptions GetDefaultOptions ()
        {
            return new MblOptions { PassPhrase = Properties.Settings.Default.MBLPassPhrase };
        }

        public override ResourceOptions GetOptions (object widget)
        {
            var panel = widget as StackPanel;
            if (null == panel) // passphrase widget used for reading
                return GetDefaultOptions();
            var layout = (ComboBox)panel.Children[0];
            return new MblOptions {
                NameLength     = 1 == layout.SelectedIndex ? 0x10 : 2 == layout.SelectedIndex ? 0x38 : 0,
                PassPhrase     = ((TextBox)panel.Children[2]).Text,
                KeepExtensions = true == ((CheckBox)panel.Children[3]).IsChecked,
            };
        }

        public override object GetCreationWidget ()
        {
            var panel = new StackPanel();
            panel.Children.Add (new ComboBox {
                ItemsSource = new[] { "Variable name length", "16-byte names", "56-byte names" },
                SelectedIndex = 0,
            });
            panel.Children.Add (new TextBlock { Text = "Script passphrase (may be empty)" });
            panel.Children.Add (new TextBox());
            panel.Children.Add (new CheckBox { Content = "Keep file extensions", IsChecked = false });
            return panel;
        }

        // extensions that GARbro appends to names based on file contents
        static readonly string[] DetectedExtensions = { ".prs", ".ogg", ".wav", ".bmp", ".png" };

        public override void Create (Stream output, IEnumerable<Entry> list, ResourceOptions options,
                                     EntryCallback callback)
        {
            var mbl_options = GetOptions<MblOptions> (options);
            var key = Encodings.cp932.GetBytes (mbl_options.PassPhrase ?? "");
            var encoding = Encodings.cp932.WithFatalFallback();

            var files = list.ToList();
            if (!IsSaneCount (files.Count))
                throw new InvalidFormatException();
            var names = new List<byte[]> (files.Count);
            var used = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
            foreach (var entry in files)
            {
                var name = Path.GetFileName (entry.Name);
                var ext = Path.GetExtension (name);
                if (!mbl_options.KeepExtensions && DetectedExtensions.Contains (ext, StringComparer.OrdinalIgnoreCase))
                    name = name.Substring (0, name.Length - ext.Length);
                name = name.ToUpperInvariant();
                if (!used.Add (name))
                    throw new InvalidFileName (entry.Name, "Duplicate entry name");
                if (name.EndsWith (".S")) // extension is stored after the terminating zero
                    name = name.Substring (0, name.Length-2) + "\0S";
                names.Add (encoding.GetBytes (name));
            }
            int name_length = mbl_options.NameLength;
            bool is_variable = 0 == name_length;
            if (is_variable)
                name_length = names.Max (n => n.Length) + 1;
            for (int i = 0; i < names.Count; ++i)
            {
                if (names[i].Length > name_length || name_length > 0xff)
                    throw new InvalidFileName (files[i].Name, "File name is too long");
            }
            if (null != callback)
                callback (files.Count+1, null, null);

            int header_size = is_variable ? 8 : 4;
            int record_size = name_length + 8;
            var index = new byte[files.Count * record_size];
            long start = output.Position;
            output.Position = start + header_size + index.Length;
            for (int i = 0; i < files.Count; ++i)
            {
                if (null != callback)
                    callback (i, files[i], arcStrings.MsgAddingFile);
                var path = Path.GetFullPath (files[i].Name);
                uint offset = checked ((uint)(output.Position - start));
                uint size;
                using (var input = File.OpenRead (path))
                {
                    size = checked ((uint)input.Length);
                    if (0 == size)
                        throw new InvalidFileName (files[i].Name, "Empty files cannot be stored");
                    // same rule as reading: *.s files, and everything in a "*_data" archive
                    var dir_name = Path.GetFileName (Path.GetDirectoryName (path)) ?? "";
                    if (path.EndsWith (".s", StringComparison.OrdinalIgnoreCase)
                        || dir_name.EndsWith ("_data", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var proxy = new ProxyStream (output, true))
                        using (var encrypted = new CryptoStream (proxy, new MblScriptTransform (key),
                                                                 CryptoStreamMode.Write))
                            input.CopyTo (encrypted);
                    }
                    else
                        input.CopyTo (output);
                }

                int pos = i * record_size;
                Buffer.BlockCopy (names[i], 0, index, pos, names[i].Length);
                LittleEndian.Pack (offset, index, pos+name_length);
                LittleEndian.Pack (size, index, pos+name_length+4);
            }
            if (null != callback)
                callback (files.Count, null, arcStrings.MsgWritingIndex);

            long end = output.Position;
            output.Position = start;
            using (var writer = new BinaryWriter (output, Encoding.ASCII, true))
            {
                writer.Write (files.Count);
                if (is_variable)
                    writer.Write (name_length);
                writer.Write (index);
            }
            output.Position = end;
        }

        public override object GetAccessWidget ()
        {
            return new GUI.WidgetMBL();
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class GraMblOpener : ArchiveFormat
    {
        public override string         Tag { get { return "MBL/GRA"; } }
        public override string Description { get { return "Marble engine graphics archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return false; } }
        public override bool      CanWrite { get { return false; } }

        public override ArcFile TryOpen (ArcView file)
        {
            uint filename_len = file.View.ReadUInt32 (0);
            int count = file.View.ReadInt32 (4);
            if (filename_len < 8 || filename_len > 0x40 || !IsSaneCount (count))
                return null;
            var arc_name = Path.GetFileNameWithoutExtension (file.Name);
            if (!arc_name.Equals ("mg_gra", StringComparison.InvariantCultureIgnoreCase))
                return null;

            uint index_offset = 8;
            uint index_size = (8u + filename_len) * (uint)count;
            if (index_size > file.View.Reserve (index_offset, index_size))
                return null;
            var dir = new List<Entry> (count);
            for (int i = 0; i < count; ++i)
            {
                string name = file.View.ReadString (index_offset, filename_len);
                if (0 == name.Length)
                    break;
                name = name.ToLowerInvariant();
                index_offset += filename_len;
                var entry = new Entry {
                    Name    = Path.ChangeExtension (name, "bmp"),
                    Type    = "image",
                    Offset  = file.View.ReadUInt32 (index_offset),
                    Size    = file.View.ReadUInt32 (index_offset+4),
                };
                if (entry.Offset < index_size || !entry.CheckPlacement (file.MaxOffset))
                    return null;
                dir.Add (entry);
                index_offset += 8;
            }
            if (0 == dir.Count || (1 == dir.Count && count > 1))
                return null;
            return new ArcFile (file, this, dir);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var input = arc.File.CreateStream (entry.Offset, entry.Size);
            if (input.PeekByte() != 0x78)
                return input;
            return new ZLibStream (input, CompressionMode.Decompress);
        }
    }
}
