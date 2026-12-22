using System;
using System.Collections.Generic;

namespace UEToVS.Engine.Index.Text
{
    /// <summary>
    /// The three-character keys of the full-text index. Every character is folded to one byte, so a key is 24 bits:
    /// ASCII letters lower-cased, line breaks and tabs as a blank (a word at the end of a line is still followed by
    /// something, which is what makes two-character queries answerable), everything else (CJK comments …) hashed into
    /// the upper half. Folding only ever adds candidates; the scan of the candidate files decides.
    /// </summary>
    public static class Trigrams
    {
        public const int KeySpace = 1 << 24;

        public static byte Fold(char c)
        {
            if (c < 0x80)
            {
                if (c >= 'A' && c <= 'Z') return (byte)(c + 32);
                if (c == '\n' || c == '\r' || c == '\t') return (byte)' ';
                return (byte)c;
            }
            c = char.ToLowerInvariant(c);
            return (byte)(0x80 | (((c * 0x9E37) >> 7) & 0x7F));
        }

        /// <summary>The keys every text containing <paramref name="query"/> has; empty for fewer than three characters.</summary>
        public static int[] OfQuery(string query)
        {
            if (query == null || query.Length < 3) return Array.Empty<int>();
            var set = new HashSet<int>();
            int key = (Fold(query[0]) << 8) | Fold(query[1]);
            for (int i = 2; i < query.Length; i++)
            {
                key = ((key << 8) | Fold(query[i])) & 0xFFFFFF;
                set.Add(key);
            }
            var keys = new int[set.Count];
            set.CopyTo(keys);
            return keys;
        }

        /// <summary>For a two-character query: the first key of the 256 that start with it.</summary>
        public static int PrefixOfPair(string query) => (Fold(query[0]) << 16) | (Fold(query[1]) << 8);
    }

    /// <summary>Collects the distinct keys of one text. One per worker: it owns a 2 MB bit set that is reused between files.</summary>
    public sealed class TrigramCollector
    {
        private readonly ulong[] _bits = new ulong[Trigrams.KeySpace / 64];
        private int[] _found = new int[4096];

        /// <summary>The distinct keys of <paramref name="text"/>, in no particular order.</summary>
        public int[] Collect(string text)
        {
            int n = 0;
            if (!string.IsNullOrEmpty(text))
            {
                // the text is treated as ending in a blank, like every line does
                int key = (' ' << 8) | Trigrams.Fold(text[0]);
                for (int i = 1; i <= text.Length; i++)
                {
                    byte b = i < text.Length ? Trigrams.Fold(text[i]) : (byte)' ';
                    key = ((key << 8) | b) & 0xFFFFFF;
                    ulong mask = 1UL << (key & 63);
                    ref ulong word = ref _bits[key >> 6];
                    if ((word & mask) != 0) continue;
                    word |= mask;
                    if (n == _found.Length) Array.Resize(ref _found, n * 2);
                    _found[n++] = key;
                }
            }
            var keys = new int[n];
            for (int i = 0; i < n; i++)
            {
                int k = _found[i];
                keys[i] = k;
                _bits[k >> 6] = 0; // clears neighbours too; all of them are in _found
            }
            return keys;
        }
    }
}
