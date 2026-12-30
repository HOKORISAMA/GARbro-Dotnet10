//! \file       LzssStream.cs
//! \date       Sat Jul 25 03:48:03 2015
//! \brief      LZSS compressed stream I/O
//
// Lempel–Ziv–Storer–Szymanski (LZSS) compression algorithm.
//
// C# implementation Copyright (C) 2014-2015 by morkt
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
using System.IO;

namespace GameRes.Compression
{
    public enum LzssMode
    {
        Decompress,
        Compress,
    };

    public class LzssSettings
    {
        public int     FrameSize { get; set; }
        public byte    FrameFill { get; set; }
        public int  FrameInitPos { get; set; }
    }

    public sealed class LzssCoroutine : Decompressor
    {
        Stream          m_input;
        LzssSettings    m_settings;

        public LzssSettings Settings { get { return m_settings; } }

        public override void Initialize (Stream input)
        {
            m_input = input;
            m_settings = new LzssSettings {
                FrameSize = 0x1000,
                FrameFill = 0,
                FrameInitPos = 0xFEE,
            };
        }

        protected override IEnumerator<int> Unpack ()
        {
            byte[] frame = new byte[Settings.FrameSize];
            if (Settings.FrameFill != 0)
                for (int i = 0; i < frame.Length; ++i)
                    frame[i] = Settings.FrameFill;
            int frame_pos = Settings.FrameInitPos;
            int frame_mask = Settings.FrameSize-1;
            for (;;)
            {
                int ctl = m_input.ReadByte();
                if (-1 == ctl)
                    yield break;
                for (int bit = 1; bit != 0x100; bit <<= 1)
                {
                    if (0 != (ctl & bit))
                    {
                        int b = m_input.ReadByte();
                        if (-1 == b)
                            yield break;
                        frame[frame_pos++ & frame_mask] = (byte)b;
                        m_buffer[m_pos++] = (byte)b;
                        if (0 == --m_length)
                            yield return m_pos;
                    }
                    else
                    {
                        int lo = m_input.ReadByte();
                        if (-1 == lo)
                            yield break;
                        int hi = m_input.ReadByte();
                        if (-1 == hi)
                            yield break;
                        int offset = (hi & 0xf0) << 4 | lo;
                        for (int count = 3 + (hi & 0xF); count != 0; --count)
                        {
                            byte v = frame[offset++ & frame_mask];
                            frame[frame_pos++ & frame_mask] = v;
                            m_buffer[m_pos++] = v;
                            if (0 == --m_length)
                                yield return m_pos;
                        }
                    }
                }
            }
        }
    }

    public class LzssStream : PackedStream<LzssCoroutine>
    {
        public LzssStream (Stream input, LzssMode mode = LzssMode.Decompress, bool leave_open = false)
            : base (input, leave_open)
        {
            if (mode != LzssMode.Decompress)
                throw new NotImplementedException ("LzssStream compression not implemented");
        }

        public LzssSettings   Config  { get { return Reader.Settings; } }
    }

    /// <summary>
    /// Streaming LZSS compressor, counterpart of LzssReader. Without settings it uses the
    /// reader's defaults (4096-byte zero-filled frame, initial position 0xFEE). Frame size
    /// must be a power of two up to 4096, as match offsets are 12 bits wide. Memory use
    /// does not depend on input size. The stream is complete only after Dispose.
    /// </summary>
    public sealed unsafe class LzssWriter : Stream
    {
        const int F = 18, Threshold = 2;

        readonly int    N, Nil;
        readonly Stream m_output;
        readonly bool   m_leave_open;
        readonly int[]  m_tree;
        readonly byte[] m_text;
        readonly byte[] m_code = new byte[17];

        // valid only while the arrays are pinned
        int* lson, rson, dad;
        byte* text;

        int  m_s, m_r;
        int  m_len;        // bytes in the lookahead
        int  m_advance;    // bytes to shift in before the next token, 0 while priming
        int  m_match_pos, m_match_len;
        int  m_code_len = 1;
        int  m_mask = 1;
        bool m_disposed;

        public LzssWriter (Stream output, bool leave_open = false)
            : this (output, new LzssSettings { FrameSize = 0x1000, FrameFill = 0, FrameInitPos = 0xFEE }, leave_open)
        {
        }

        public LzssWriter (Stream output, LzssSettings settings, bool leave_open = false)
        {
            int size = settings.FrameSize;
            if (size < 2 * F || size > 0x1000 || (size & (size - 1)) != 0)
                throw new ArgumentException ("LZSS frame size must be a power of two between 64 and 4096.", "settings");
            N = Nil = size;
            m_output = output;
            m_leave_open = leave_open;
            m_tree = new int[(N + 1) + (N + 257) + (N + 1)];
            m_text = new byte[N + F - 1];
            if (settings.FrameFill != 0)
                for (int i = 0; i < m_text.Length; ++i)
                    m_text[i] = settings.FrameFill;
            m_r = settings.FrameInitPos & (N - 1);
            m_s = (m_r + F) & (N - 1);
            for (int i = N + 1; i <= N + 256; ++i)
                m_tree[(N + 1) + i] = Nil;
            for (int i = 0; i < N; ++i)
                m_tree[(N + 1) + (N + 257) + i] = Nil;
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
        public override void Flush () { } // a partial code group cannot be flushed

        public override void Write (byte[] buffer, int offset, int count)
        {
            if (m_disposed)
                throw new ObjectDisposedException ("LzssWriter");
            if (offset < 0 || count < 0 || count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException();
            fixed (int* tree = m_tree)
            fixed (byte* frame = m_text)
            {
                Attach (tree, frame);
                for (int end = offset + count; offset < end; ++offset)
                {
                    byte c = buffer[offset];
                    if (0 == m_advance)
                    {
                        int tail = (m_r + m_len) & (N - 1);
                        text[tail] = c;
                        if (tail < F - 1)
                            text[tail + N] = c;
                        if (++m_len == F)
                            Prime();
                        continue;
                    }
                    Delete (m_s);
                    text[m_s] = c;
                    if (m_s < F - 1)
                        text[m_s + N] = c;
                    m_s = (m_s + 1) & (N - 1);
                    m_r = (m_r + 1) & (N - 1);
                    Insert (m_r);
                    if (0 == --m_advance)
                        Encode();
                }
            }
        }

        protected override void Dispose (bool disposing)
        {
            if (disposing && !m_disposed)
            {
                Finish();
                m_disposed = true;
                if (!m_leave_open)
                    m_output.Dispose();
            }
            base.Dispose (disposing);
        }

        void Finish ()
        {
            fixed (int* tree = m_tree)
            fixed (byte* frame = m_text)
            {
                Attach (tree, frame);
                if (0 == m_advance && m_len > 0)
                    Prime();
                while (m_len > 0)
                {
                    Delete (m_s);
                    m_s = (m_s + 1) & (N - 1);
                    m_r = (m_r + 1) & (N - 1);
                    if (--m_len != 0)
                        Insert (m_r);
                    if (0 == --m_advance && m_len > 0)
                        Encode();
                }
            }
            if (m_code_len > 1)
                m_output.Write (m_code, 0, m_code_len);
        }

        void Attach (int* tree, byte* frame)
        {
            lson = tree;
            rson = tree + (N + 1);
            dad  = tree + (N + 1) + (N + 257);
            text = frame;
        }

        void Prime ()
        {
            for (int i = 1; i <= F; ++i)
                Insert ((m_r - i) & (N - 1));
            Insert (m_r);
            Encode();
        }

        void Encode ()
        {
            if (m_match_len > m_len)
                m_match_len = m_len;
            if (m_match_len <= Threshold)
            {
                m_match_len = 1;
                m_code[0] |= (byte)m_mask;
                m_code[m_code_len++] = text[m_r];
            }
            else
            {
                m_code[m_code_len++] = (byte)m_match_pos;
                m_code[m_code_len++] = (byte)(((m_match_pos >> 4) & 0xF0) | (m_match_len - (Threshold + 1)));
            }
            if (0x100 == (m_mask <<= 1))
            {
                m_output.Write (m_code, 0, m_code_len);
                m_code[0] = 0;
                m_code_len = 1;
                m_mask = 1;
            }
            m_advance = m_match_len;
        }

        void Insert (int rr)
        {
            int cmp = 1; m_match_len = 0;
            byte* key = text + rr;
            int p = N + 1 + key[0];
            rson[rr] = lson[rr] = Nil;
            for (; ; )
            {
                if (cmp >= 0)
                {
                    if (rson[p] != Nil) p = rson[p];
                    else { rson[p] = rr; dad[rr] = p; return; }
                }
                else
                {
                    if (lson[p] != Nil) p = lson[p];
                    else { lson[p] = rr; dad[rr] = p; return; }
                }
                int i = 1;
                byte* pb = text + p;
                for (; i < F; i++)
                {
                    cmp = key[i] - pb[i];
                    if (cmp != 0) break;
                }
                if (i > m_match_len)
                {
                    m_match_pos = p;
                    if ((m_match_len = i) >= F) break;
                }
            }
            dad[rr] = dad[p]; lson[rr] = lson[p]; rson[rr] = rson[p];
            dad[lson[p]] = rr; dad[rson[p]] = rr;
            if (rson[dad[p]] == p) rson[dad[p]] = rr; else lson[dad[p]] = rr;
            dad[p] = Nil;
        }

        void Delete (int p)
        {
            int q;
            if (dad[p] == Nil) return;
            if (rson[p] == Nil) q = lson[p];
            else if (lson[p] == Nil) q = rson[p];
            else
            {
                q = lson[p];
                if (rson[q] != Nil)
                {
                    do { q = rson[q]; } while (rson[q] != Nil);
                    rson[dad[q]] = lson[q]; dad[lson[q]] = dad[q];
                    lson[q] = lson[p]; dad[lson[p]] = q;
                }
                rson[q] = rson[p]; dad[rson[p]] = q;
            }
            dad[q] = dad[p];
            if (rson[dad[p]] == p) rson[dad[p]] = q; else lson[dad[p]] = q;
            dad[p] = Nil;
        }
    }

    public class LzssReader : IDisposable
    {
        BinaryReader    m_input;
        byte[]          m_output;
        int             m_size;

        public BinaryReader Input { get { return m_input; } }
        public byte[]        Data { get { return m_output; } }
        public int      FrameSize { get; set; }
        public byte     FrameFill { get; set; }
        public int   FrameInitPos { get; set; }

        public LzssReader (Stream input, int input_length, int output_length)
        {
            m_input = new BinaryReader (input, System.Text.Encoding.ASCII, true);
            m_output = new byte[output_length];
            m_size = input_length;

            FrameSize = 0x1000;
            FrameFill = 0;
            FrameInitPos = 0xfee;
        }

        public void Unpack ()
        {
            int dst = 0;
            var frame = new byte[FrameSize];
            if (FrameFill != 0)
                for (int i = 0; i < frame.Length; ++i)
                    frame[i] = FrameFill;
            int frame_pos = FrameInitPos;
            int frame_mask = FrameSize-1;
            int remaining = (int)m_size;
            while (remaining > 0)
            {
                int ctl = m_input.ReadByte();
                --remaining;
                for (int bit = 1; remaining > 0 && bit != 0x100; bit <<= 1)
                {
                    if (dst >= m_output.Length)
                        return;
                    if (0 != (ctl & bit))
                    {
                        byte b = m_input.ReadByte();
                        --remaining;
                        frame[frame_pos++] = b;
                        frame_pos &= frame_mask;
                        m_output[dst++] = b;
                    }
                    else
                    {
                        if (remaining < 2)
                            return;
                        int lo = m_input.ReadByte();
                        int hi = m_input.ReadByte();
                        remaining -= 2;
                        int offset = (hi & 0xf0) << 4 | lo;
                        for (int count = 3 + (hi & 0xF); count != 0; --count)
                        {
                            if (dst >= m_output.Length)
                                break;
                            byte v = frame[offset++];
                            offset &= frame_mask;
                            frame[frame_pos++] = v;
                            frame_pos &= frame_mask;
                            m_output[dst++] = v;
                        }
                    }
                }
            }
        }

        #region IDisposable Members
        bool disposed = false;

        public void Dispose ()
        {
            Dispose (true);
            GC.SuppressFinalize (this);
        }

        protected virtual void Dispose (bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    m_input.Dispose();
                }
                disposed = true;
            }
        }
        #endregion
    }
}
