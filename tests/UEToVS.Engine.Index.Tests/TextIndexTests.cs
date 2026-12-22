using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UEToVS.Contracts;
using UEToVS.Engine.Index.Text;
using Xunit;

namespace UEToVS.Engine.Index.Tests
{
    public class TextIndexTests
    {
        private static void Put(TextIndex idx, TrigramCollector c, string path, string text, ItemOrigin origin = ItemOrigin.Project, long ticks = 1) =>
            idx.Add(new TextFileRecord { Path = path, Size = text.Length, Ticks = ticks, Origin = origin }, c.Collect(text));

        private static string[] Paths(TextIndex idx, string query) =>
            idx.Candidates(query).Select(c => c.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray();

        [Fact]
        public void CandidatesContainEveryFileWithTheText()
        {
            using var dir = new TempDir();
            using var idx = new TextIndex(dir.Path);
            var c = new TrigramCollector();
            Put(idx, c, "/p/A.cpp", "void AActor::BeginPlay()\n{\n\tSuper::BeginPlay();\n}\n");
            Put(idx, c, "/p/B.cpp", "// 初始化背包\nvoid UInv::Init() { Slots.Reset(); }\n");
            Put(idx, c, "/p/C.h", "#define MAX_SLOTS 32\nint x");
            idx.Flush();

            Assert.Equal(new[] { "/p/A.cpp" }, Paths(idx, "beginplay"));          // case folded
            Assert.Equal(new[] { "/p/A.cpp" }, Paths(idx, "Super::BeginPlay();"));
            Assert.Equal(new[] { "/p/B.cpp" }, Paths(idx, "初始化背包"));
            Assert.Contains("/p/B.cpp", Paths(idx, "背包"));                        // two characters: the 256 keys that start with them
            Assert.Equal(new[] { "/p/C.h" }, Paths(idx, "MAX_SLOTS 32"));
            Assert.Contains("/p/C.h", Paths(idx, " x"));                           // last word of the file
            Assert.Contains("/p/C.h", Paths(idx, "32"));                           // two characters at the end of a line
            Assert.Empty(Paths(idx, "NoSuchThing"));
            Assert.Null(idx.Candidates("a"));
            Assert.Equal(3, idx.Stats().Files);
        }

        [Fact]
        public void SurvivesReopen_AndChangedFilesArePendingUntilFlushed()
        {
            using var dir = new TempDir();
            var c = new TrigramCollector();
            using (var idx = new TextIndex(dir.Path))
            {
                Put(idx, c, "/p/A.cpp", "alpha beta gamma");
                Put(idx, c, "/p/B.cpp", "delta epsilon");
                idx.Flush();
                idx.Invalidate("/P/b.CPP"); // paths compare like the file system does
            }
            using (var idx = new TextIndex(dir.Path))
            {
                Assert.Equal(new[] { "/p/A.cpp" }, Paths(idx, "gamma"));
                Assert.Empty(Paths(idx, "epsilon"));             // the dead bit was saved
                Assert.True(idx.IsCurrent("/p/A.cpp", 16, 1));
                Assert.False(idx.IsCurrent("/p/A.cpp", 99, 2));  // changed on disk

                idx.MarkPending("/p/A.cpp", ItemOrigin.Project); // its copy is dropped and every query scans it until it is indexed again
                Assert.DoesNotContain(idx.Candidates("gamma"), x => !x.Pending);
                var cand = idx.Candidates("whatever text");
                Assert.Single(cand);
                Assert.True(cand[0].Pending);

                Put(idx, c, "/p/A.cpp", "alpha omega", ticks: 2);
                idx.Flush();
                Assert.Equal(0, idx.PendingCount);
                Assert.Equal(new[] { "/p/A.cpp" }, Paths(idx, "omega"));
                Assert.Empty(Paths(idx, "gamma"));
                Assert.Equal(1, idx.Stats().Files);
            }
        }

        [Fact]
        public void RemoveWhereAndWornShards()
        {
            using var dir = new TempDir();
            using var idx = new TextIndex(dir.Path);
            var c = new TrigramCollector();
            for (int i = 0; i < 10; i++) Put(idx, c, "/p/F" + i + ".cpp", "common text number" + i + " unique" + i);
            idx.Flush();
            Assert.Equal(10, Paths(idx, "common text").Length);
            Assert.Equal(7, idx.RemoveWhere(f => f.Path.EndsWith("1.cpp") || f.Path.EndsWith("2.cpp") || f.Path.EndsWith("3.cpp")));
            Assert.Equal(3, Paths(idx, "common text").Length);
            var again = idx.DropWornShards();
            Assert.Equal(3, again.Count);
            Assert.Equal(0, idx.Stats().Shards);
            Assert.Empty(Directory.GetFiles(dir.Path));
        }

        [Fact]
        public void ManyFilesAcrossShardsAgreeWithAPlainScan()
        {
            using var dir = new TempDir();
            using var idx = new TextIndex(dir.Path);
            var c = new TrigramCollector();
            var rnd = new Random(7);
            string[] words = { "FVector", "GetActorLocation", "UPROPERTY", "TArray<int32>", "nullptr", "BeginPlay", "check(", "return", "int32", "Tick" };
            var texts = new Dictionary<string, string>();
            for (int i = 0; i < 600; i++)
            {
                var parts = new List<string>();
                for (int k = 0; k < 6; k++) parts.Add(words[rnd.Next(words.Length)]);
                string text = string.Join(k_sep(rnd), parts);
                texts["/p/F" + i + ".cpp"] = text;
                Put(idx, c, "/p/F" + i + ".cpp", text);
                if (i % 150 == 149) idx.Flush(); // four shards
            }
            Assert.Equal(4, idx.Stats().Shards);
            foreach (string q in new[] { "GetActorLocation", "tarray<int32>", "check(", "Tick\nreturn", "ck", "t3" })
            {
                var expected = texts.Where(t => Normal(t.Value).Contains(Normal(q))).Select(t => t.Key).ToHashSet();
                var got = Paths(idx, q).ToHashSet();
                Assert.True(expected.IsSubsetOf(got), q); // never misses a file; may list more
            }
            Assert.Equal(texts.Count(t => t.Value.Contains("GetActorLocation")), Paths(idx, "GetActorLocation").Length); // exact for a selective word
        }

        private static string k_sep(Random r) => r.Next(3) == 0 ? "\n" : " ";

        private static string Normal(string s) => s.ToLowerInvariant().Replace('\n', ' ');

        [Fact]
        public void ScannerFindsLines()
        {
            string text = "int A;\r\n\tvoid Foo(); // foo here\r\nfoobar = Foo;\nlast foo";
            var hits = TextScanner.Find(text, "foo", false, false, 10, out bool more);
            Assert.False(more);
            Assert.Equal(new[] { 1, 2, 3 }, hits.Select(h => h.Line).ToArray());
            Assert.Equal("void Foo(); // foo here", hits[0].Preview);
            Assert.Equal(5, hits[0].PreviewColumn);
            Assert.Equal(6, hits[0].Column);

            Assert.Equal(new[] { 1, 2 }, TextScanner.Find(text, "Foo", true, false, 10, out _).Select(h => h.Line).ToArray());
            var whole = TextScanner.Find(text, "foo", false, true, 10, out _);
            Assert.Equal(new[] { 1, 2, 3 }, whole.Select(h => h.Line).ToArray());
            Assert.Equal(9, whole[1].Column); // "foobar" is skipped, "= Foo" is the word
            Assert.Single(TextScanner.Find(text, "foo", false, false, 1, out more));
            Assert.True(more);

            string longLine = new string('x', 500) + " needle " + new string('y', 500);
            var one = TextScanner.Find(longLine, "needle", false, false, 5, out _).Single();
            Assert.True(one.Preview.Length <= TextScanner.MaxPreview * 2);
            Assert.Equal("needle", one.Preview.Substring(one.PreviewColumn, one.Length));
        }
    }
}
