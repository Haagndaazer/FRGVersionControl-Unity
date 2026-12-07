using System;
using System.Collections.Generic;
using System.Text;

namespace FRGVersionControl.Core.SaveImpact
{
    /// <summary>The bytes [S, E) of a UTF-8 buffer. S and E are offsets into the whole buffer.</summary>
    internal readonly struct Seg
    {
        public readonly byte[] B;
        public readonly int S;
        public readonly int E;

        public Seg(byte[] b, int s, int e)
        {
            B = b;
            S = s;
            E = e;
        }

        public int Length => E - S;
        public ReadOnlySpan<byte> Span => new ReadOnlySpan<byte>(B, S, E - S);
        public Seg Sub(int s, int e) => new Seg(B, s, e);
        public bool SameAs(Seg other) => Span.SequenceEqual(other.Span);
        public string Text() => Utf8.Strict.GetString(B, S, E - S);
    }

    /// <summary>Searches and slices over UTF-8 bytes without decoding them.</summary>
    internal static class Utf8
    {
        public static readonly UTF8Encoding Strict = new UTF8Encoding(false, true);

        public static byte[] Bytes(string s) => Strict.GetBytes(s);

        /// <summary>Throws <see cref="DecoderFallbackException"/> when the bytes aren't valid UTF-8.</summary>
        public static void Validate(byte[] bytes) => Strict.GetCharCount(bytes, 0, bytes.Length);

        /// <summary>The first <paramref name="token"/> lying wholly inside [from, to), or -1.</summary>
        public static int IndexOf(Seg t, byte[] token, int from, int to)
        {
            if (to - from < token.Length) return -1;
            int i = new ReadOnlySpan<byte>(t.B, from, to - from).IndexOf(token);
            return i < 0 ? -1 : from + i;
        }

        public static int IndexOf(Seg t, byte value, int from, int to)
        {
            if (to <= from) return -1;
            int i = new ReadOnlySpan<byte>(t.B, from, to - from).IndexOf(value);
            return i < 0 ? -1 : from + i;
        }

        /// <summary>True when <paramref name="token"/> starts at <paramref name="pos"/> and ends inside the segment.</summary>
        public static bool At(Seg t, int pos, byte[] token) =>
            pos >= t.S && pos + token.Length <= t.E && new ReadOnlySpan<byte>(t.B, pos, token.Length).SequenceEqual(token);

        public static bool Same(Seg a, int atA, Seg b, int atB, int length) =>
            new ReadOnlySpan<byte>(a.B, atA, length).SequenceEqual(new ReadOnlySpan<byte>(b.B, atB, length));

        public static string Text(Seg t, int s, int e) => Strict.GetString(t.B, s, e - s);

        /// <summary>The pieces between newlines, as <see cref="string.Split(char[])"/> on '\n' gives them.</summary>
        public static List<Seg> Lines(Seg t)
        {
            var lines = new List<Seg>();
            int pos = t.S;
            while (true)
            {
                int nl = IndexOf(t, (byte)'\n', pos, t.E);
                if (nl < 0)
                {
                    lines.Add(t.Sub(pos, t.E));
                    return lines;
                }
                lines.Add(t.Sub(pos, nl));
                pos = nl + 1;
            }
        }
    }

    /// <summary>A growing byte buffer that hands over its array without copying it.</summary>
    internal sealed class ByteBuilder
    {
        private byte[] m_Buffer;
        private int m_Length;

        public ByteBuilder(int capacity)
        {
            m_Buffer = new byte[Math.Max(16, capacity)];
        }

        public void Append(byte[] source, int start, int count)
        {
            Ensure(count);
            Buffer.BlockCopy(source, start, m_Buffer, m_Length, count);
            m_Length += count;
        }

        public void Append(byte[] source) => Append(source, 0, source.Length);

        public void Append(Seg s) => Append(s.B, s.S, s.Length);

        public void Append(byte value)
        {
            Ensure(1);
            m_Buffer[m_Length++] = value;
        }

        public Seg ToSeg() => new Seg(m_Buffer, 0, m_Length);

        private void Ensure(int more)
        {
            if (m_Length + more <= m_Buffer.Length) return;
            var grown = new byte[Math.Max(m_Buffer.Length * 2, m_Length + more)];
            Buffer.BlockCopy(m_Buffer, 0, grown, 0, m_Length);
            m_Buffer = grown;
        }
    }

    /// <summary>Compares segments by their bytes.</summary>
    internal sealed class SegContent : IEqualityComparer<Seg>
    {
        public static readonly SegContent Instance = new SegContent();

        public bool Equals(Seg a, Seg b) => a.SameAs(b);

        public int GetHashCode(Seg s)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = s.S; i < s.E; i++)
                {
                    h ^= s.B[i];
                    h *= 16777619;
                }
                return (int)h;
            }
        }
    }
}
