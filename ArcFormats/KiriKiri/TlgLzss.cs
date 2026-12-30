//! \file       TlgLzss.cs
//! \date       2026 Dec 30
//! \brief      LZSS compressor for KiriKiri TLG images.
//

using System;

namespace GameRes.Formats.KiriKiri
{
    /// <summary>
    /// Binary tree LZSS compressor producing the token format of TVPTLG5DecompressSlide.
    /// </summary>
    internal class TlgLzss
    {
        const int N         = 4096;
        const int F         = 273;
        const int Threshold = 2;
        const int Nil       = N;

        readonly int[]  m_lson = new int[N+1];
        readonly int[]  m_rson = new int[N+257];
        readonly int[]  m_dad  = new int[N+1];
        readonly byte[] m_text = new byte[N+F-1];

        int m_match_pos;
        int m_match_len;

        /// <param name="input">Data to compress.</param>
        /// <param name="history">Ring contents, oldest byte first.</param>
        /// <param name="start">Ring write position at the start of <paramref name="input"/>.</param>
        public static byte[] Compress (byte[] input, byte[] history, int start)
        {
            if (history.Length != N)
                throw new ArgumentException ("history");
            return new TlgLzss().Pack (input, history, start & (N-1));
        }

        byte[] Pack (byte[] input, byte[] history, int start)
        {
            if (0 == input.Length)
                return new byte[0];
            var output = new byte[input.Length + input.Length / 8 + 32];
            for (int i = N+1; i <= N+256; ++i)
                m_rson[i] = Nil;
            for (int i = 0; i < N; ++i)
                m_dad[i] = Nil;
            for (int i = 0; i < N; ++i)
                Put ((start+i) & (N-1), history[i]);

            int r = start;
            int s = (start - (N-F)) & (N-1);
            int src = 0;
            int len;
            for (len = 0; len < F && src < input.Length; ++len)
                Put ((r+len) & (N-1), input[src++]);

            for (int i = 0; i < N-F; ++i)
                Insert ((s+i) & (N-1));
            Insert (r);

            var code = new byte[26];
            int code_ptr = 1;
            int dst = 0;
            byte mask = 1;
            do
            {
                if (m_match_len > len)
                    m_match_len = len;
                if (m_match_len <= Threshold)
                {
                    m_match_len = 1;
                    code[code_ptr++] = m_text[r];
                }
                else
                {
                    code[0] |= mask;
                    code[code_ptr++] = (byte)m_match_pos;
                    int high = (m_match_pos >> 8) & 0x0F;
                    if (m_match_len < 18)
                        code[code_ptr++] = (byte)(high | ((m_match_len-3) << 4));
                    else
                    {
                        code[code_ptr++] = (byte)(high | 0xF0);
                        code[code_ptr++] = (byte)(m_match_len-18);
                    }
                }
                if (0 == (mask <<= 1))
                {
                    Buffer.BlockCopy (code, 0, output, dst, code_ptr);
                    dst += code_ptr;
                    code[0] = 0;
                    code_ptr = 1;
                    mask = 1;
                }
                int last_match = m_match_len;
                int j;
                for (j = 0; j < last_match && src < input.Length; ++j)
                {
                    Delete (s);
                    Put (s, input[src++]);
                    s = (s+1) & (N-1);
                    r = (r+1) & (N-1);
                    Insert (r);
                }
                while (j++ < last_match)
                {
                    Delete (s);
                    s = (s+1) & (N-1);
                    r = (r+1) & (N-1);
                    if (--len != 0)
                        Insert (r);
                }
            }
            while (len > 0);

            if (code_ptr > 1)
            {
                Buffer.BlockCopy (code, 0, output, dst, code_ptr);
                dst += code_ptr;
            }
            Array.Resize (ref output, dst);
            return output;
        }

        void Put (int i, byte c)
        {
            m_text[i] = c;
            if (i < F-1)
                m_text[i+N] = c;
        }

        void Insert (int r)
        {
            int cmp = 1;
            m_match_len = 0;
            int p = N+1 + m_text[r];
            m_rson[r] = m_lson[r] = Nil;
            for (;;)
            {
                var branch = cmp >= 0 ? m_rson : m_lson;
                if (branch[p] != Nil)
                    p = branch[p];
                else
                {
                    branch[p] = r;
                    m_dad[r] = p;
                    return;
                }
                int i;
                for (i = 1; i < F; ++i)
                {
                    cmp = m_text[r+i] - m_text[p+i];
                    if (cmp != 0)
                        break;
                }
                if (i > m_match_len)
                {
                    m_match_pos = p;
                    if ((m_match_len = i) >= F)
                        break;
                }
            }
            m_dad[r]  = m_dad[p];
            m_lson[r] = m_lson[p];
            m_rson[r] = m_rson[p];
            m_dad[m_lson[p]] = r;
            m_dad[m_rson[p]] = r;
            if (m_rson[m_dad[p]] == p)
                m_rson[m_dad[p]] = r;
            else
                m_lson[m_dad[p]] = r;
            m_dad[p] = Nil;
        }

        void Delete (int p)
        {
            if (Nil == m_dad[p])
                return;
            int q;
            if (Nil == m_rson[p])
                q = m_lson[p];
            else if (Nil == m_lson[p])
                q = m_rson[p];
            else
            {
                q = m_lson[p];
                if (m_rson[q] != Nil)
                {
                    do
                    {
                        q = m_rson[q];
                    }
                    while (m_rson[q] != Nil);
                    m_rson[m_dad[q]] = m_lson[q];
                    m_dad[m_lson[q]] = m_dad[q];
                    m_lson[q] = m_lson[p];
                    m_dad[m_lson[p]] = q;
                }
                m_rson[q] = m_rson[p];
                m_dad[m_rson[p]] = q;
            }
            m_dad[q] = m_dad[p];
            if (m_rson[m_dad[p]] == p)
                m_rson[m_dad[p]] = q;
            else
                m_lson[m_dad[p]] = q;
            m_dad[p] = Nil;
        }
    }
}
