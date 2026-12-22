using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UEToVS.Contracts;
using UEToVS.Engine.Indexing;
using UEToVS.Engine.IntelliSense;
using UEToVS.Engine.Navigation;
using UEToVS.Engine.Unreal;
using Xunit;

namespace UEToVS.Engine.Tests
{
    /// <summary>v0.12.1: long-lived tables must not keep objects alive past the caches that own them, nor duplicate big strings.</summary>
    public sealed class MemoryRetentionTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "uetovs-mem-" + Guid.NewGuid().ToString("N"));

        public MemoryRetentionTests() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); }
            catch (IOException) { } // temp folder: leftovers are harmless
        }

        private string Header(int i)
        {
            string p = Path.Combine(_dir, "H" + i + ".h");
            File.WriteAllText(p, "class UThing" + i + " { public: int Value" + i + "; };\n");
            return p;
        }

        private static TypeMembers Members(string name, params (string Path, DocumentModel Doc)[] sources)
        {
            var t = new TypeMembers { QualifiedName = name };
            t.Sources.AddRange(sources);
            return t;
        }

        [Fact]
        public void MemberTables_DropEntriesWhoseDocumentsTheCacheEvicted()
        {
            var docs = new DocumentCache(maxEntries: 4);
            var paths = Enumerable.Range(0, 8).Select(Header).ToArray();
            var cache = new MemberTableCache();
            var first = docs.GetFile(paths[0]);
            cache.Add("UThing0", Members("UThing0", (paths[0], first)), docs);
            var second = docs.GetFile(paths[1]);
            cache.Add("UThing1", Members("UThing1", (paths[1], second)), docs);
            Assert.True(cache.TryGet("UThing0", docs, out _));
            Assert.Equal(2, cache.Count);

            // parse enough other files that the first two leave the 4-entry document cache
            for (int i = 2; i < paths.Length; i++) docs.GetFile(paths[i]);
            Assert.Null(docs.Peek(paths[0]));
            Assert.False(cache.TryGet("UThing2", docs, out _)); // any lookup notices the eviction
            Assert.Equal(0, cache.Count);
            Assert.Equal(2, cache.Pruned);
        }

        [Fact]
        public void MemberTables_KeepEntriesWhileTheirDocumentsAreCached()
        {
            var docs = new DocumentCache(maxEntries: 8);
            var paths = Enumerable.Range(0, 3).Select(Header).ToArray();
            var cache = new MemberTableCache();
            var doc = docs.GetFile(paths[0]);
            cache.Add("UThing0", Members("UThing0", (paths[0], doc)), docs);
            docs.GetFile(paths[1]);
            docs.GetFile(paths[2]);
            Assert.True(cache.TryGet("UThing0", docs, out var members));
            Assert.Same(doc, members.Sources[0].Doc);
            Assert.Equal(0, cache.Pruned);
        }

        [Fact]
        public void AssetWalk_GivesTheSameAssetsAsTheItemList()
        {
            string content = Path.Combine(_dir, "Content");
            foreach (var rel in new[] { "BP_Root.uasset", "Characters/BP_Hero.uasset", "Characters/Sub/L_Map.umap", "__ExternalActors__/X.uasset", "Notes.txt" })
            {
                string p = Path.Combine(content, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllBytes(p, Array.Empty<byte>());
            }
            var root = new IndexRoot(content, ItemOrigin.Project, RootKind.Content, "/Game");
            var expected = AssetLister.List(new[] { root });
            var table = new AssetTable();
            int count = AssetLister.Walk(new[] { root }, (file, dir, r) => table.Upsert(file, dir, r.Origin));
            Assert.Equal(3, count);
            var actual = table.Snapshot().Select(a => a.ToItem()).OrderBy(a => a.ObjectPath, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(expected.Select(a => (a.Name, a.FilePath, a.ObjectPath, a.ClassName, a.Origin)),
                actual.Select(a => (a.Name, a.FilePath, a.ObjectPath, a.ClassName, a.Origin)));
            Assert.Contains(actual, a => a.ObjectPath == "/Game/Characters/Sub/L_Map.L_Map" && a.ClassName == "World");
        }

        [Fact]
        public void BlueprintIndex_SharesTheAssetPathAndKeepsObjectPathsOnlyForBlueprints()
        {
            string hero = Path.Combine(_dir, "B_Hero.uasset");
            File.WriteAllBytes(hero, BlueprintIndexTests.Package(-8, 1009, new[] { "LyraCharacter", "Health" }, new Dictionary<string, string>
            {
                ["ParentClass"] = "/Script/CoreUObject.Class'/Script/LyraGame.LyraCharacter'",
                ["NativeParentClass"] = "/Script/CoreUObject.Class'/Script/LyraGame.LyraCharacter'",
                ["GeneratedClass"] = "/Script/Engine.BlueprintGeneratedClass'/Game/B_Hero.B_Hero_C'",
            }));
            string texture = Path.Combine(_dir, "T_Noise.uasset");
            File.WriteAllBytes(texture, BlueprintIndexTests.Package(-8, 1009, new[] { "Noise" }, new Dictionary<string, string>()));

            var first = new BlueprintIndex();
            first.Refresh(new[] { (hero, "/Game/B_Hero.B_Hero"), (texture, "/Game/T_Noise.T_Noise") }, CancellationToken.None);
            string file = BlueprintIndex.DefaultPath(_dir);
            first.Save(file);

            var loaded = new BlueprintIndex();
            Assert.True(loaded.Load(file));
            // the asset table's own string instances, as the engine passes them
            string heroPath = new string(hero.ToCharArray()), texturePath = new string(texture.ToCharArray());
            Assert.Equal(0, loaded.Refresh(new[] { (heroPath, "/Game/B_Hero.B_Hero"), (texturePath, "/Game/T_Noise.T_Noise") }, CancellationToken.None));
            var bp = Assert.Single(loaded.Searchable);
            Assert.Same(heroPath, bp.FilePath);
            Assert.Equal("/Game/B_Hero.B_Hero", bp.ObjectPath);
            Assert.Single(loaded.Derived(new[] { "LyraCharacter" }));
            Assert.Equal(2, loaded.Count);
        }
    }
}
