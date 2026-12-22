using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using UEToVS.Contracts;

namespace UEToVS.Engine.Index.Text
{
    /// <summary>One indexed file as a shard records it.</summary>
    public struct TextFileRecord
    {
        public string Path;
        public long Size;
        public long Ticks;
        public ItemOrigin Origin;
    }

    /// <summary>
    /// An immutable part of the full-text index: some thousand files and, for every key, the files that contain it.
    /// Read through a memory mapping, nothing of it is copied to the managed heap; only the "dead" bits (files that
    /// changed or went away since) are in memory and in a small side file.
    ///
    /// Layout (little endian): header · file records · record offsets · path hashes (sorted) · key table (sorted,
    /// with a closing entry) · postings (ascending file ids as varint deltas).
    /// </summary>
    public sealed unsafe class TextShard : IDisposable
    {
        public const uint Magic = 0x53585455; // "UTXS"
        public const int Version = 1;
        public const int HeaderSize = 64;

        private readonly MemoryMappedFile _map;
        private readonly MemoryMappedViewAccessor _view;
        private readonly byte* _base;
        private readonly long _length;
        private readonly long _offFiles, _offFileIndex, _offPathHash, _offKeys, _offPostings, _postingsLength;
        private readonly ulong[] _dead;
        private int _deadCount;
        private bool _deadDirty;

        public string FilePath { get; }
        public int FileCount { get; }
        public int KeyCount { get; }
        public long DiskBytes => _length;
        public int DeadCount => _deadCount;
        public int LiveCount => FileCount - _deadCount;

        private string DeadPath => FilePath + ".dead";

        public TextShard(string path)
        {
            FilePath = path;
            _length = new FileInfo(path).Length;
            if (_length < HeaderSize) throw new InvalidDataException("text shard too short");
            _map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _base = p + _view.PointerOffset;
            try
            {
                if (*(uint*)_base != Magic || *(int*)(_base + 4) != Version) throw new InvalidDataException("not a text shard of this version");
                FileCount = *(int*)(_base + 8);
                KeyCount = *(int*)(_base + 12);
                _offFiles = *(long*)(_base + 16);
                _offFileIndex = *(long*)(_base + 24);
                _offPathHash = *(long*)(_base + 32);
                _offKeys = *(long*)(_base + 40);
                _offPostings = *(long*)(_base + 48);
                _postingsLength = *(long*)(_base + 56);
                if (FileCount < 0 || KeyCount < 0 || _offPostings + _postingsLength != _length || _offKeys + (KeyCount + 1L) * 8 != _offPostings
                    || _offPathHash + FileCount * 12L != _offKeys || _offFileIndex + FileCount * 4L != _offPathHash || _offFiles != HeaderSize)
                    throw new InvalidDataException("text shard is damaged");
                _dead = new ulong[(FileCount + 63) / 64];
                LoadDead();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void LoadDead()
        {
            try
            {
                if (!File.Exists(DeadPath)) return;
                var bytes = File.ReadAllBytes(DeadPath);
                if (bytes.Length != _dead.Length * 8) return;
                Buffer.BlockCopy(bytes, 0, _dead, 0, bytes.Length);
                int n = 0;
                foreach (ulong w in _dead) n += System.Numerics.BitOperations.PopCount(w);
                _deadCount = n;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>Writes the dead bits when they changed since the last call.</summary>
        public void SaveDead()
        {
            if (!_deadDirty) return;
            var bytes = new byte[_dead.Length * 8];
            Buffer.BlockCopy(_dead, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(DeadPath, bytes);
            _deadDirty = false;
        }

        public bool IsDead(int id) => (_dead[id >> 6] & (1UL << (id & 63))) != 0;

        public bool Kill(int id)
        {
            if (IsDead(id)) return false;
            _dead[id >> 6] |= 1UL << (id & 63);
            _deadCount++;
            _deadDirty = true;
            return true;
        }

        public TextFileRecord File_(int id)
        {
            byte* r = _base + _offFiles + *(uint*)(_base + _offFileIndex + id * 4L);
            int len = *(ushort*)(r + 17);
            return new TextFileRecord
            {
                Size = *(long*)r, Ticks = *(long*)(r + 8), Origin = (ItemOrigin)r[16],
                Path = Encoding.UTF8.GetString(r + 19, len),
            };
        }

        /// <summary>Case-insensitive, like the file system the paths come from.</summary>
        public static ulong PathHash(string path)
        {
            ulong h = 14695981039346656037UL;
            foreach (char ch in path)
            {
                char c = ch == '\\' ? '/' : char.ToUpperInvariant(ch);
                h = (h ^ (byte)c) * 1099511628211UL;
                h = (h ^ (byte)(c >> 8)) * 1099511628211UL;
            }
            return h;
        }

        public static bool SamePath(string a, string b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                char x = a[i] == '\\' ? '/' : char.ToUpperInvariant(a[i]);
                char y = b[i] == '\\' ? '/' : char.ToUpperInvariant(b[i]);
                if (x != y) return false;
            }
            return true;
        }

        /// <summary>The id of <paramref name="path"/> in this shard (dead or alive), or -1.</summary>
        public int Find(string path, ulong hash)
        {
            byte* t = _base + _offPathHash;
            int lo = 0, hi = FileCount - 1;
            while (lo <= hi)
            {
                int mid = (int)(((uint)lo + (uint)hi) >> 1);
                ulong h = *(ulong*)(t + mid * 12L);
                if (h < hash) lo = mid + 1;
                else if (h > hash) hi = mid - 1;
                else
                {
                    // equal hashes are neighbours: walk both ways
                    int i = mid;
                    while (i > 0 && *(ulong*)(t + (i - 1) * 12L) == hash) i--;
                    for (; i < FileCount && *(ulong*)(t + i * 12L) == hash; i++)
                    {
                        int id = *(int*)(t + i * 12L + 8);
                        if (SamePath(File_(id).Path, path)) return id;
                    }
                    return -1;
                }
            }
            return -1;
        }

        private int KeyIndex(int key)
        {
            byte* t = _base + _offKeys;
            int lo = 0, hi = KeyCount - 1;
            uint k = (uint)key;
            while (lo <= hi)
            {
                int mid = (int)(((uint)lo + (uint)hi) >> 1);
                uint v = *(uint*)(t + mid * 8L);
                if (v < k) lo = mid + 1;
                else if (v > k) hi = mid - 1;
                else return mid;
            }
            return ~lo;
        }

        private void Decode(int keyIndex, List<int> into)
        {
            byte* t = _base + _offKeys + keyIndex * 8L;
            byte* p = _base + _offPostings + *(uint*)(t + 4);
            byte* end = _base + _offPostings + *(uint*)(t + 12);
            int id = -1;
            while (p < end)
            {
                uint v = 0;
                int shift = 0;
                byte b;
                do
                {
                    b = *p++;
                    v |= (uint)(b & 0x7F) << shift;
                    shift += 7;
                }
                while ((b & 0x80) != 0 && p < end);
                id += (int)v + 1;
                into.Add(id);
            }
        }

        private long PostingBytes(int keyIndex)
        {
            byte* t = _base + _offKeys + keyIndex * 8L;
            return (long)*(uint*)(t + 12) - *(uint*)(t + 4);
        }

        /// <summary>The live files that contain every one of <paramref name="keys"/> (ids ascending).</summary>
        public List<int> Intersect(int[] keys)
        {
            var result = new List<int>();
            if (keys.Length == 0) return result;
            var idx = new int[keys.Length];
            for (int i = 0; i < keys.Length; i++)
            {
                idx[i] = KeyIndex(keys[i]);
                if (idx[i] < 0) return result; // a key no file here has
            }
            Array.Sort(idx, (a, b) => PostingBytes(a).CompareTo(PostingBytes(b))); // shortest list first
            Decode(idx[0], result);
            var other = new List<int>();
            for (int i = 1; i < idx.Length && result.Count > 0; i++)
            {
                other.Clear();
                Decode(idx[i], other);
                int w = 0, j = 0;
                for (int r = 0; r < result.Count; r++)
                {
                    int id = result[r];
                    while (j < other.Count && other[j] < id) j++;
                    if (j < other.Count && other[j] == id) result[w++] = id;
                }
                result.RemoveRange(w, result.Count - w);
            }
            RemoveDead(result);
            return result;
        }

        /// <summary>The live files that contain any key in [first, first + count), for two-character queries.</summary>
        public List<int> Union(int first, int count)
        {
            int i = KeyIndex(first);
            if (i < 0) i = ~i;
            var seen = new HashSet<int>();
            var buffer = new List<int>();
            byte* t = _base + _offKeys;
            for (; i < KeyCount && *(uint*)(t + i * 8L) < (uint)(first + count); i++)
            {
                buffer.Clear();
                Decode(i, buffer);
                foreach (int id in buffer) seen.Add(id);
            }
            var result = new List<int>(seen);
            result.Sort();
            RemoveDead(result);
            return result;
        }

        private void RemoveDead(List<int> ids)
        {
            if (_deadCount == 0) return;
            ids.RemoveAll(IsDead);
        }

        public void Dispose()
        {
            if (_base != null) _view?.SafeMemoryMappedViewHandle.ReleasePointer();
            _view?.Dispose();
            _map?.Dispose();
        }
    }

    /// <summary>Collects files and their keys and writes them as one shard.</summary>
    public sealed class TextShardBuilder
    {
        private readonly List<TextFileRecord> _files = new List<TextFileRecord>();
        private ulong[] _pairs = new ulong[1 << 16];
        private int _count;

        public int FileCount => _files.Count;
        public int PairCount => _count;

        public void Add(TextFileRecord file, int[] keys)
        {
            uint id = (uint)_files.Count;
            _files.Add(file);
            if (_count + keys.Length > _pairs.Length) Array.Resize(ref _pairs, Math.Max(_pairs.Length * 2, _count + keys.Length));
            foreach (int k in keys) _pairs[_count++] = ((ulong)(uint)k << 32) | id;
        }

        /// <summary>Writes the shard to <paramref name="path"/> (through a temporary file) and empties the builder.</summary>
        public void Write(string path)
        {
            Array.Sort(_pairs, 0, _count);
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            using (var w = new BinaryWriter(fs, Encoding.UTF8))
            {
                w.Write(new byte[TextShard.HeaderSize]);
                long offFiles = fs.Position;
                var offsets = new uint[_files.Count];
                for (int i = 0; i < _files.Count; i++)
                {
                    offsets[i] = (uint)(fs.Position - offFiles);
                    var f = _files[i];
                    var bytes = Encoding.UTF8.GetBytes(f.Path);
                    if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("path too long");
                    w.Write(f.Size);
                    w.Write(f.Ticks);
                    w.Write((byte)f.Origin);
                    w.Write((ushort)bytes.Length);
                    w.Write(bytes);
                }
                long offFileIndex = fs.Position;
                foreach (uint o in offsets) w.Write(o);
                long offPathHash = fs.Position;
                var hashes = new (ulong Hash, int Id)[_files.Count];
                for (int i = 0; i < hashes.Length; i++) hashes[i] = (TextShard.PathHash(_files[i].Path), i);
                Array.Sort(hashes, (a, b) => a.Hash != b.Hash ? a.Hash.CompareTo(b.Hash) : a.Id.CompareTo(b.Id));
                foreach (var h in hashes)
                {
                    w.Write(h.Hash);
                    w.Write(h.Id);
                }
                long offKeys = fs.Position;
                int keyCount = 0;
                for (int i = 0; i < _count; i++)
                    if (i == 0 || (_pairs[i] >> 32) != (_pairs[i - 1] >> 32)) keyCount++;
                // postings into memory first: the key table (which precedes them) needs their offsets
                using (var postings = new MemoryStream(Math.Max(1024, _count + _count / 4)))
                {
                    uint prevKey = 0;
                    int prevId = -1;
                    for (int i = 0; i < _count; i++)
                    {
                        uint key = (uint)(_pairs[i] >> 32);
                        int id = (int)(uint)_pairs[i];
                        if (i == 0 || key != prevKey)
                        {
                            w.Write(key);
                            w.Write((uint)postings.Position);
                            prevKey = key;
                            prevId = -1;
                        }
                        uint delta = (uint)(id - prevId - 1);
                        prevId = id;
                        while (delta >= 0x80)
                        {
                            postings.WriteByte((byte)(delta | 0x80));
                            delta >>= 7;
                        }
                        postings.WriteByte((byte)delta);
                    }
                    if (postings.Length > uint.MaxValue) throw new InvalidDataException("text shard too large");
                    w.Write(uint.MaxValue);
                    w.Write((uint)postings.Length);
                    long offPostings = fs.Position;
                    postings.Position = 0;
                    postings.CopyTo(fs);
                    fs.Position = 0;
                    w.Write(TextShard.Magic);
                    w.Write(TextShard.Version);
                    w.Write(_files.Count);
                    w.Write(keyCount);
                    w.Write(offFiles);
                    w.Write(offFileIndex);
                    w.Write(offPathHash);
                    w.Write(offKeys);
                    w.Write(offPostings);
                    w.Write(postings.Length);
                }
            }
            File.Move(tmp, path, true);
            _files.Clear();
            _count = 0;
            if (_pairs.Length > 1 << 20) _pairs = new ulong[1 << 16]; // do not keep the big buffer between shards
        }
    }
}
