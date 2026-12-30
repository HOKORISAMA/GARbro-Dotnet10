//! \file       TlgEncoder.cs
//! \date       2026 Dec 30
//! \brief      Lossless KiriKiri TLG5/TLG6 encoder.
//

using System;
using System.IO;
using System.Text;

namespace GameRes.Formats.KiriKiri
{
    /// <summary>
    /// Encodes top-to-bottom BGRA pixels, 4 bytes per pixel.
    /// </summary>
    internal class TlgEncoder
    {
        readonly byte[] m_pixels;
        readonly int    m_width;
        readonly int    m_height;
        readonly int    m_colors;

        const int BlockHeight = 4; // TLG5

        public TlgEncoder (byte[] pixels, int width, int height, int colors)
        {
            m_pixels = pixels;
            m_width = width;
            m_height = height;
            m_colors = colors;
        }

        public void Write (Stream output, int version, bool wrap_sds)
        {
            if (5 == version && 1 == m_colors)
                throw new InvalidFormatException ("TLG5 does not support grayscale images");

            byte[] body;
            using (var mem = new MemoryStream())
            using (var writer = new BinaryWriter (mem))
            {
                writer.Write (Encoding.ASCII.GetBytes (5 == version ? "TLG5.0\0raw\x1a" : "TLG6.0\0raw\x1a"));
                writer.Write ((byte)m_colors);
                if (5 == version)
                    PackV5 (writer);
                else
                    PackV6 (writer);
                writer.Flush();
                body = mem.ToArray();
            }
            using (var file = new BinaryWriter (output, Encoding.ASCII, true))
            {
                if (wrap_sds)
                {
                    file.Write (Encoding.ASCII.GetBytes ("TLG0.0\0sds\x1a"));
                    file.Write (body.Length);
                }
                file.Write (body);
            }
        }

        void PackV5 (BinaryWriter writer)
        {
            // vertical difference, horizontal difference, then color decorrelation
            var planes = new byte[m_colors][];
            for (int c = 0; c < m_colors; ++c)
                planes[c] = new byte[m_width * m_height];
            int stride = m_width * 4;
            var diff = new int[4];
            for (int y = 0; y < m_height; ++y)
            for (int x = 0; x < m_width; ++x)
            {
                int pos = y * stride + x * 4;
                for (int c = 0; c < m_colors; ++c)
                {
                    int d = m_pixels[pos+c] - (y > 0 ? m_pixels[pos-stride+c] : 0);
                    if (x > 0)
                        d -= m_pixels[pos-4+c] - (y > 0 ? m_pixels[pos-stride-4+c] : 0);
                    diff[c] = d;
                }
                int dst = y * m_width + x;
                planes[0][dst] = (byte)(diff[0] - diff[1]);
                planes[1][dst] = (byte)diff[1];
                planes[2][dst] = (byte)(diff[2] - diff[1]);
                if (4 == m_colors)
                    planes[3][dst] = (byte)diff[3];
            }

            writer.Write (m_width);
            writer.Write (m_height);
            writer.Write (BlockHeight);

            int block_count = (m_height - 1) / BlockHeight + 1;
            var block_sizes = new int[block_count];
            var history = new byte[4096];
            int ring_pos = 0;
            using (var mem = new MemoryStream())
            using (var blocks = new BinaryWriter (mem))
            {
                for (int i = 0; i < block_count; ++i)
                {
                    int y = i * BlockHeight;
                    var raw = new byte[Math.Min (BlockHeight, m_height - y) * m_width];
                    for (int c = 0; c < m_colors; ++c)
                    {
                        Buffer.BlockCopy (planes[c], y * m_width, raw, 0, raw.Length);
                        var packed = TlgLzss.Compress (raw, history, ring_pos);
                        bool use_packed = packed.Length < raw.Length;
                        var chunk = use_packed ? packed : raw;
                        blocks.Write ((byte)(use_packed ? 0 : 1));
                        blocks.Write (chunk.Length);
                        blocks.Write (chunk);
                        block_sizes[i] += 5 + chunk.Length;
                        // raw chunks do not update decoder's LZSS ring
                        if (use_packed)
                            ring_pos = UpdateHistory (history, ring_pos, raw);
                    }
                }
                blocks.Flush();
                foreach (var size in block_sizes)
                    writer.Write (size);
                writer.Write (mem.ToArray());
            }
        }

        static int UpdateHistory (byte[] history, int ring_pos, byte[] data)
        {
            int n = data.Length;
            if (n >= history.Length)
                Buffer.BlockCopy (data, n - history.Length, history, 0, history.Length);
            else
            {
                Buffer.BlockCopy (history, n, history, 0, history.Length - n);
                Buffer.BlockCopy (data, 0, history, history.Length - n, n);
            }
            return (ring_pos + n) & 0xFFF;
        }

        // inverse color transforms, indexed by filter type >> 1
        static readonly int[][] InverseTransform = {
            new[] {1,0,0, 0,1,0, 0,0,1},    new[] {1,255,0, 0,1,0, 0,255,1},
            new[] {1,0,0, 255,1,0, 0,255,1}, new[] {1,255,0, 0,1,255, 0,0,1},
            new[] {1,1,255, 255,1,0, 0,255,1}, new[] {1,0,255, 255,1,0, 0,0,1},
            new[] {1,255,0, 0,1,0, 0,0,1},  new[] {1,0,0, 255,1,0, 0,0,1},
            new[] {1,0,0, 0,1,0, 0,255,1},  new[] {1,255,0, 0,1,255, 255,1,1},
            new[] {1,0,255, 0,1,255, 0,0,1}, new[] {1,0,0, 255,1,0, 255,0,1},
            new[] {1,0,0, 0,1,255, 255,0,1}, new[] {1,255,1, 0,1,255, 255,0,1},
            new[] {1,255,0, 1,1,255, 255,0,1}, new[] {1,0,0, 254,1,0, 254,0,1},
        };

        void PackV6 (BinaryWriter writer)
        {
            var residuals = GetResiduals();
            var filter_types = SelectFilters (residuals);
            int x_block_count = (m_width + 7) / 8;

            var lanes = new byte[m_colors][];
            for (int c = 0; c < m_colors; ++c)
                lanes[c] = new byte[m_width * m_height];
            var values = new byte[4];
            for (int y = 0; y < m_height; ++y)
            for (int x = 0; x < m_width; ++x)
            {
                int ft = filter_types[(y / 8) * x_block_count + x / 8];
                int pos = y * m_width + x;
                Transform (residuals[ft & 1], pos * 4, InverseTransform[ft >> 1], values);
                for (int c = 0; c < m_colors; ++c)
                    lanes[c][pos] = values[c];
            }

            var packed_filters = TlgLzss.Compress (filter_types, MakeFilterHistory(), 0);
            int max_bit_length = 0;
            using (var mem = new MemoryStream())
            using (var blocks = new BinaryWriter (mem))
            {
                for (int y = 0; y < m_height; y += 8)
                {
                    int rows = Math.Min (8, m_height - y);
                    var line = new byte[rows * m_width];
                    for (int c = 0; c < m_colors; ++c)
                    {
                        Reorder (lanes[c], y, rows, line);
                        var golomb = new GolombWriter();
                        golomb.Pack (line);
                        max_bit_length = Math.Max (max_bit_length, golomb.BitLength);
                        blocks.Write (golomb.BitLength);
                        blocks.Write (golomb.ToArray());
                    }
                }
                blocks.Flush();

                writer.Write ((byte)0);
                writer.Write ((byte)0);
                writer.Write ((byte)0);
                writer.Write (m_width);
                writer.Write (m_height);
                writer.Write (max_bit_length);
                writer.Write (packed_filters.Length);
                writer.Write (packed_filters);
                writer.Write (mem.ToArray());
            }
        }

        /// <summary>Returns prediction errors for MED [0] and AVG [1] predictors.</summary>
        byte[][] GetResiduals ()
        {
            var residuals = new byte[2][];
            residuals[0] = new byte[m_width * m_height * 4];
            residuals[1] = new byte[m_width * m_height * 4];
            int stride = m_width * 4;
            for (int y = 0; y < m_height; ++y)
            for (int x = 0; x < m_width; ++x)
            for (int c = 0; c < 4; ++c)
            {
                int pos = y * stride + x * 4 + c;
                bool opaque = 3 == m_colors && 3 == c;
                int edge = opaque ? 0xFF : 0;
                int pixel = opaque ? 0xFF : m_pixels[pos];
                int left = x > 0 ? (opaque ? 0xFF : m_pixels[pos-4]) : edge;
                int up = y > 0 ? (opaque ? 0xFF : m_pixels[pos-stride]) : edge;
                int up_left = x > 0 && y > 0 ? (opaque ? 0xFF : m_pixels[pos-stride-4]) : edge;
                int max = Math.Max (left, up);
                int min = Math.Min (left, up);
                int med = up_left >= max ? min : up_left <= min ? max : left + up - up_left;
                residuals[0][pos] = (byte)(pixel - med);
                residuals[1][pos] = (byte)(pixel - ((left + up + 1) >> 1));
            }
            return residuals;
        }

        void Transform (byte[] src, int pos, int[] m, byte[] dst)
        {
            int b = src[pos], g = src[pos+1], r = src[pos+2];
            dst[0] = (byte)(m[0] * b + m[1] * g + m[2] * r);
            dst[1] = (byte)(m[3] * b + m[4] * g + m[5] * r);
            dst[2] = (byte)(m[6] * b + m[7] * g + m[8] * r);
            dst[3] = src[pos+3];
        }

        /// <summary>Selects the cheapest filter type for every 8x8 block.</summary>
        byte[] SelectFilters (byte[][] residuals)
        {
            int x_block_count = (m_width + 7) / 8;
            int block_count = x_block_count * ((m_height + 7) / 8);
            var filter_types = new byte[block_count];
            var best_cost = new long[block_count];
            var cost = new long[block_count];
            var values = new byte[4];
            for (int i = 0; i < block_count; ++i)
                best_cost[i] = long.MaxValue;

            int type_count = m_colors >= 3 ? 32 : 2;
            for (int ft = 0; ft < type_count; ++ft)
            {
                Array.Clear (cost, 0, cost.Length);
                for (int y = 0; y < m_height; ++y)
                for (int x = 0; x < m_width; ++x)
                {
                    Transform (residuals[ft & 1], (y * m_width + x) * 4, InverseTransform[ft >> 1], values);
                    int block = (y / 8) * x_block_count + x / 8;
                    for (int c = 0; c < m_colors; ++c)
                        cost[block] += EstimateBits (values[c]);
                }
                for (int i = 0; i < block_count; ++i)
                {
                    if (cost[i] < best_cost[i])
                    {
                        best_cost[i] = cost[i];
                        filter_types[i] = (byte)ft;
                    }
                }
            }
            return filter_types;
        }

        static int EstimateBits (byte value)
        {
            int magnitude = value > 127 ? 256 - value : value;
            if (0 == magnitude)
                return 0;
            int bits = 2;
            for (; magnitude != 0; magnitude >>= 1)
                bits += 2;
            return bits;
        }

        static byte[] MakeFilterHistory ()
        {
            var text = new byte[4096];
            int p = 0;
            for (int i = 0; i < 32; ++i)
            for (int j = 0; j < 16; ++j)
            {
                for (int k = 0; k < 4; ++k)
                    text[p++] = (byte)i;
                for (int k = 0; k < 4; ++k)
                    text[p++] = (byte)j;
            }
            return text;
        }

        /// <summary>Arranges a row of 8x8 blocks into the zigzag order expected by decoder.</summary>
        void Reorder (byte[] lane, int y, int rows, byte[] line)
        {
            for (int i = 0; i * 8 < m_width; ++i)
            {
                int width = Math.Min (m_width - i * 8, 8);
                int start = i * rows * 8;
                for (int row = 0; row < rows; ++row)
                {
                    int dst_row = 0 != (i & 1) ? rows - 1 - row : row;
                    bool reverse = 0 != ((y + row) & 1);
                    for (int x = 0; x < width; ++x)
                    {
                        int dst_x = reverse ? width - 1 - x : x;
                        line[start + dst_row * width + dst_x] = lane[(y + row) * m_width + i * 8 + x];
                    }
                }
            }
        }
    }

    /// <summary>
    /// Adaptive Golomb coder matching TVPTLG6DecodeGolombValues.
    /// </summary>
    internal class GolombWriter
    {
        byte[] m_buffer = new byte[0x400];
        int    m_bits;

        public int BitLength { get { return m_bits; } }

        static readonly int[,] RunLengths = {
            {3,7,15,27,63,108,223,448,130},
            {3,5,13,24,51,95,192,384,257},
            {2,5,12,21,39,86,155,320,384},
            {2,3,9,18,33,61,129,258,511},
        };

        static readonly byte[,] BitLengthTable = MakeBitLengthTable();

        static byte[,] MakeBitLengthTable ()
        {
            var table = new byte[1024, 4];
            for (int n = 0; n < 4; ++n)
            {
                int a = 0;
                for (int i = 0; i < 9; ++i)
                for (int j = 0; j < RunLengths[n,i]; ++j)
                    table[a++, n] = (byte)i;
            }
            return table;
        }

        public void Pack (byte[] values)
        {
            Put (values[0] != 0 ? 1u : 0u, 1);
            int a = 0;
            int n = 3;
            int i = 0;
            while (i < values.Length)
            {
                bool non_zero = values[i] != 0;
                int end = i;
                while (end < values.Length && (values[end] != 0) == non_zero)
                    ++end;
                PutRunLength (end - i);
                if (non_zero)
                {
                    for (; i < end; ++i)
                    {
                        int s = (sbyte)values[i];
                        int v = s > 0 ? 2 * s - 1 : -2 * s - 2;
                        int k = BitLengthTable[a, n];
                        int q = v >> k;
                        ulong rest = (ulong)(v & ((1 << k) - 1));
                        if (q + (m_bits & 7) > 31)
                        {
                            Escape (q);
                            Put (rest, k);
                        }
                        else
                            Put ((1ul << q) | (rest << (q+1)), q + 1 + k);
                        a += v >> 1;
                        if (--n < 0)
                        {
                            a >>= 1;
                            n = 3;
                        }
                    }
                }
                i = end;
            }
        }

        public byte[] ToArray ()
        {
            var output = new byte[(m_bits + 7) / 8];
            Buffer.BlockCopy (m_buffer, 0, output, 0, output.Length);
            return output;
        }

        void PutRunLength (int count)
        {
            int z = 0;
            while (0 != (count >> (z+1)))
                ++z;
            Put ((1ul << z) | ((ulong)(count - (1 << z)) << (z+1)), 2 * z + 1);
        }

        void Put (ulong value, int count)
        {
            int pos = m_bits >> 3;
            Reserve (pos + 10);
            for (value <<= m_bits & 7; value != 0; value >>= 8)
                m_buffer[pos++] |= (byte)value;
            m_bits += count;
        }

        // decoder skips 5 bytes, the last of them holds unary prefix length
        void Escape (int q)
        {
            int pos = (m_bits >> 3) + 5;
            Reserve (pos + 10);
            m_buffer[pos-1] = (byte)q;
            m_bits = pos * 8;
        }

        void Reserve (int size)
        {
            if (size > m_buffer.Length)
                Array.Resize (ref m_buffer, Math.Max (size, m_buffer.Length * 2));
        }
    }
}
