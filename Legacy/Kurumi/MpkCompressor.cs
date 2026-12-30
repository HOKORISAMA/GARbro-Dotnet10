//! \file       MpkCompressor.cs
//! \date       2026 Dec 30
//! \brief      Kurumi LZ77/Huffman compressor.
//

using System;
using System.Collections.Generic;
using System.IO;

namespace GameRes.Formats.Kurumi
{
    internal sealed class MpkCompressor : Stream
    {
        const int TreeSize     = 0x1FE;
        const int DistCount    = 16;
        const int MinMatch     = 3;
        const int MaxMatch     = 256;
        const int MaxDistance  = 0x4000; // distance tree can only describe 15 symbols
        const int BlockTokens  = 0x7FFF;
        const int MaxCodeLen   = 16;
        const int HashBits     = 15;
        const int MaxChain     = 64;
        const int NiceMatch    = 64;

        struct Token
        {
            public int Symbol;   // literal byte, or match length + 253
            public int Distance; // match distance - 1
        }

        const int Lookahead    = MaxMatch + MinMatch; // needed to encode a position
        const int BufferSize   = MaxDistance + 0x10000;

        readonly Stream  m_output;
        readonly bool    m_leave_open;
        readonly Token[] m_tokens = new Token[BlockTokens];
        readonly byte[]  m_data = new byte[BufferSize];
        readonly int[]   m_head = new int[1 << HashBits];
        readonly int[]   m_prev = new int[MaxDistance]; // ring buffer, MaxDistance is a power of 2
        int     m_base;   // input position of m_data[0]
        int     m_end;    // number of bytes received
        int     m_pos;    // number of bytes encoded
        int     m_count;  // tokens in the current block
        uint    m_bits;
        int     m_bit_count;
        bool    m_disposed;

        /// <summary>Compressed data is complete only after Dispose.</summary>
        public MpkCompressor (Stream output, bool leave_open = false)
        {
            m_output = output;
            m_leave_open = leave_open;
            for (int i = 0; i < m_head.Length; ++i)
                m_head[i] = -1;
        }

        public override bool  CanRead { get { return false; } }
        public override bool  CanSeek { get { return false; } }
        public override bool CanWrite { get { return !m_disposed; } }
        public override long   Length { get { throw new NotSupportedException(); } }
        public override long Position
        {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override int Read (byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        public override long Seek (long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength (long value) { throw new NotSupportedException(); }
        public override void Flush () { } // a partial block cannot be flushed

        public override void Write (byte[] buffer, int offset, int count)
        {
            if (m_disposed)
                throw new ObjectDisposedException ("MpkCompressor");
            while (count > 0)
            {
                if (m_end - m_base == BufferSize)
                    Slide();
                int chunk = Math.Min (count, BufferSize - (m_end - m_base));
                Buffer.BlockCopy (buffer, offset, m_data, m_end - m_base, chunk);
                m_end = checked (m_end + chunk);
                offset += chunk;
                count  -= chunk;
                Encode (Lookahead);
            }
        }

        protected override void Dispose (bool disposing)
        {
            if (disposing && !m_disposed)
            {
                Encode (1);
                if (m_count > 0)
                    PackBlock (m_count);
                FlushBits();
                m_disposed = true;
                if (!m_leave_open)
                    m_output.Dispose();
            }
            base.Dispose (disposing);
        }

        /// <summary>Discard data that is no longer reachable by matches.</summary>
        void Slide ()
        {
            int shift = m_pos - m_base - MaxDistance;
            if (shift <= 0)
                return;
            Buffer.BlockCopy (m_data, shift, m_data, 0, m_end - m_base - shift);
            m_base += shift;
        }

        /// <summary>Encode while at least <paramref name="required"/> bytes are pending.</summary>
        void Encode (int required)
        {
            while (m_end - m_pos >= required)
            {
                int current = m_pos - m_base;
                int best_len = 0, best_dist = 0;
                if (m_pos + MinMatch <= m_end)
                {
                    int max_len = Math.Min (MaxMatch, m_end - m_pos);
                    int limit = Math.Max (0, m_pos - MaxDistance + 1);
                    int chain = MaxChain;
                    for (int cand = m_head[Hash (m_data, current)]; cand >= limit && chain > 0;
                         cand = m_prev[cand & (MaxDistance-1)], --chain)
                    {
                        int match = cand - m_base;
                        int len = 0;
                        while (len < max_len && m_data[match+len] == m_data[current+len])
                            ++len;
                        if (len > best_len)
                        {
                            best_len = len;
                            best_dist = m_pos - cand;
                            if (len >= max_len || len >= NiceMatch)
                                break;
                        }
                    }
                }
                int step = 1;
                if (best_len >= MinMatch)
                {
                    m_tokens[m_count++] = new Token { Symbol = best_len + 253, Distance = best_dist - 1 };
                    step = best_len;
                }
                else
                    m_tokens[m_count++] = new Token { Symbol = m_data[current] };

                for (; step > 0; --step, ++m_pos)
                {
                    if (m_pos + MinMatch <= m_end)
                    {
                        int h = Hash (m_data, m_pos - m_base);
                        m_prev[m_pos & (MaxDistance-1)] = m_head[h];
                        m_head[h] = m_pos;
                    }
                }
                if (BlockTokens == m_count)
                {
                    PackBlock (m_count);
                    m_count = 0;
                }
            }
        }

        static int Hash (byte[] data, int pos)
        {
            uint v = (uint)(data[pos] | data[pos+1] << 8 | data[pos+2] << 16);
            return (int)(unchecked (v * 2654435761u) >> (32 - HashBits));
        }

        static int DistanceSymbol (int distance)
        {
            int bits = 0;
            for (; distance != 0; distance >>= 1)
                ++bits;
            return bits;
        }

        void PackBlock (int count)
        {
            var main_freq = new int[TreeSize];
            var dist_freq = new int[DistCount];
            for (int i = 0; i < count; ++i)
            {
                ++main_freq[m_tokens[i].Symbol];
                if (m_tokens[i].Symbol > 0xFF)
                    ++dist_freq[DistanceSymbol (m_tokens[i].Distance)];
            }
            var main_len = BuildLengths (main_freq);
            var dist_len = BuildLengths (dist_freq);

            PutBits (count, 16);
            PutMainLengths (main_len);
            PutDistLengths (dist_len);

            var main_code = BuildCodes (main_len);
            var dist_code = BuildCodes (dist_len);
            for (int i = 0; i < count; ++i)
            {
                int symbol = m_tokens[i].Symbol;
                PutBits (main_code[symbol], main_len[symbol]);
                if (symbol > 0xFF)
                {
                    int distance = m_tokens[i].Distance;
                    int d = DistanceSymbol (distance);
                    PutBits (dist_code[d], dist_len[d]);
                    if (d > 1)
                        PutBits (distance - (1 << (d-1)), d - 1);
                }
            }
        }

        void PutMainLengths (byte[] lengths)
        {
            int total = lengths.Length;
            while (total > 0 && 0 == lengths[total-1])
                --total;

            // run-length encoded as (symbol, extra value, extra bit count)
            var runs = new List<Tuple<int, int, int>>();
            for (int i = 0; i < total; )
            {
                if (lengths[i] != 0)
                {
                    runs.Add (Tuple.Create (lengths[i++] + 2, 0, 0));
                    continue;
                }
                int zeros = 0;
                while (i < total && 0 == lengths[i])
                {
                    ++zeros;
                    ++i;
                }
                while (zeros > 0)
                {
                    int n = zeros >= 20 ? Math.Min (zeros, 531) : zeros >= 3 ? Math.Min (zeros, 18) : 1;
                    if (n >= 20)
                        runs.Add (Tuple.Create (2, n - 20, 9));
                    else if (n >= 3)
                        runs.Add (Tuple.Create (1, n - 3, 4));
                    else
                        runs.Add (Tuple.Create (0, 0, 0));
                    zeros -= n;
                }
            }
            var freq = new int[19];
            foreach (var run in runs)
                ++freq[run.Item1];
            var pre_len = BuildLengths (freq);
            var pre_code = BuildCodes (pre_len);

            PutBits (pre_len.Length, 5);
            for (int i = 0; i < pre_len.Length; )
            {
                PutCodeLength (pre_len[i++]);
                if (3 == i)
                    PutBits (0, 2); // no skipped entries
            }
            PutBits (total, 9);
            foreach (var run in runs)
            {
                PutBits (pre_code[run.Item1], pre_len[run.Item1]);
                PutBits (run.Item2, run.Item3);
            }
        }

        void PutDistLengths (byte[] lengths)
        {
            int total = lengths.Length;
            while (total > 0 && 0 == lengths[total-1])
                --total;
            PutBits (total, 4);
            if (0 == total) // block has no matches
            {
                PutBits (0, 4);
                return;
            }
            for (int i = 0; i < total; ++i)
                PutCodeLength (lengths[i]);
        }

        void PutCodeLength (int length)
        {
            if (length < 7)
                PutBits (length, 3);
            else
                PutBits (((1 << (length-4)) - 1) << 1, length - 3);
        }

        /// <summary>Huffman code lengths limited to <c>MaxCodeLen</c> bits.</summary>
        static byte[] BuildLengths (int[] frequencies)
        {
            var freq = (int[])frequencies.Clone();
            var lengths = new byte[freq.Length];
            for (;;)
            {
                var weight = new List<int>();
                var symbol = new List<int>();
                for (int i = 0; i < freq.Length; ++i)
                {
                    if (freq[i] > 0)
                    {
                        weight.Add (freq[i]);
                        symbol.Add (i);
                    }
                }
                if (0 == symbol.Count)
                    return lengths;
                if (1 == symbol.Count) // decoder needs a complete code
                {
                    lengths[symbol[0]] = 1;
                    lengths[0 == symbol[0] ? 1 : 0] = 1;
                    return lengths;
                }
                int leaves = symbol.Count;
                var parent = new int[leaves * 2 - 1];
                var queue = new SortedSet<Tuple<int, int>>();
                for (int i = 0; i < leaves; ++i)
                    queue.Add (Tuple.Create (weight[i], i));
                for (int node = leaves; queue.Count > 1; ++node)
                {
                    var a = queue.Min;
                    queue.Remove (a);
                    var b = queue.Min;
                    queue.Remove (b);
                    parent[a.Item2] = parent[b.Item2] = node;
                    queue.Add (Tuple.Create (a.Item1 + b.Item1, node));
                }
                int max_depth = 0;
                for (int i = 0; i < leaves; ++i)
                {
                    int depth = 0;
                    for (int node = i; node != parent.Length - 1; node = parent[node])
                        ++depth;
                    lengths[symbol[i]] = (byte)depth;
                    max_depth = Math.Max (max_depth, depth);
                }
                if (max_depth <= MaxCodeLen)
                    return lengths;
                // flatten the distribution and try again
                for (int i = 0; i < freq.Length; ++i)
                    freq[i] = (freq[i] + 1) >> 1;
            }
        }

        /// <summary>Canonical codes for the given lengths.</summary>
        static int[] BuildCodes (byte[] lengths)
        {
            var count = new int[MaxCodeLen+1];
            foreach (var len in lengths)
                ++count[len];
            count[0] = 0;
            var next = new int[MaxCodeLen+1];
            for (int i = 1; i <= MaxCodeLen; ++i)
                next[i] = (next[i-1] + count[i-1]) << 1;
            var codes = new int[lengths.Length];
            for (int i = 0; i < lengths.Length; ++i)
            {
                if (lengths[i] != 0)
                    codes[i] = next[lengths[i]]++;
            }
            return codes;
        }

        void PutBits (int value, int count)
        {
            m_bits = m_bits << count | (uint)value & ((1u << count) - 1);
            m_bit_count += count;
            while (m_bit_count >= 8)
            {
                m_bit_count -= 8;
                m_output.WriteByte ((byte)(m_bits >> m_bit_count));
            }
        }

        void FlushBits ()
        {
            if (m_bit_count > 0)
                m_output.WriteByte ((byte)(m_bits << (8 - m_bit_count)));
            m_bit_count = 0;
        }
    }
}
