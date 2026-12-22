using System;
using System.Linq;
using System.Threading;
using UEToVS.Contracts;
using Xunit;

namespace UEToVS.Engine.Index.Tests
{
    public class SearchTests
    {
        private static SymbolIndex Build(TempDir dir, bool asDelta = false)
        {
            var engine = new[]
            {
                T.F("/ue/Engine/Actor.h", ItemOrigin.Engine,
                    T.D("AActor", SymbolKind.Class, ue: UeFlags.UClass),
                    T.D("Tick", SymbolKind.Method, "AActor"),
                    T.D("ActorComponentHelper", SymbolKind.Function),
                    T.D("UActorComponent", SymbolKind.Class, ue: UeFlags.UClass)),
                T.F("/ue/Engine/ActorComponent.h", ItemOrigin.Engine,
                    T.D("Tick", SymbolKind.Method, "UActorComponent"),
                    T.D("Tick", SymbolKind.Method, "UE::Detail::AActor")),
                T.F("/ue/Engine/Pawn.h", ItemOrigin.Engine,
                    T.D("APawn", SymbolKind.Class, ue: UeFlags.UClass),
                    T.D("Tick", SymbolKind.Method, "APawn")),
                T.F("/ue/Engine/PlayerCamera.h", ItemOrigin.Engine,
                    T.D("PlayerCameraUpdate", SymbolKind.Function),
                    T.D("PlayerCountUpdater", SymbolKind.Function),
                    T.D("UEngineThing", SymbolKind.Class)),
            };
            var project = new[]
            {
                T.F("/proj/Source/Ranking.h", ItemOrigin.Project,
                    T.D("Xxplacamxx", SymbolKind.Class),
                    T.D("PlayerCamera", SymbolKind.Class),
                    T.D("PlaCamera", SymbolKind.Class),
                    T.D("PlaCam", SymbolKind.Class),
                    T.D("UProjectThing", SymbolKind.Class),
                    T.D("ProjectHelper", SymbolKind.Function, ue: UeFlags.UFunction),
                    T.D("ProjectHelperNoUe", SymbolKind.Function)),
                T.F("/proj/Source/RecentA.h", ItemOrigin.Project, T.D("RecentThing", SymbolKind.Function)),
                T.F("/proj/Source/RecentB.h", ItemOrigin.Project, T.D("RecentThing", SymbolKind.Function, container: "Other")),
            };
            var idx = T.Open(dir.Path);
            idx.ReplaceBase(SegmentKind.Engine, engine);
            if (asDelta)
            {
                idx.ReplaceBase(SegmentKind.Project, Array.Empty<FileSymbols>());
                foreach (var f in project) idx.Update(f);
            }
            else
            {
                idx.ReplaceBase(SegmentKind.Project, project);
            }
            return idx;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Ranking_Exact_Prefix_Camel_Substring(bool asDelta)
        {
            using var dir = new TempDir();
            using var idx = Build(dir, asDelta);
            var names = T.Names(idx.Search(T.Req("placam")), ResultCategory.Type);
            Assert.Equal(new[] { "PlaCam", "PlaCamera", "PlayerCamera", "Xxplacamxx" }, names);
        }

        [Fact]
        public void CamelHumps_PCU()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var r = idx.Search(T.Req("PCU"));
            Assert.Equal("PlayerCameraUpdate", T.Names(r, ResultCategory.Symbol).First());
            var hit = r.Hits.First(h => h.Symbol?.Name == "PlayerCameraUpdate");
            Assert.Equal(new[] { 0, 1, 6, 1, 12, 1 }, hit.Highlights);
            Assert.Equal(new[] { "PlayerCameraUpdate", "PlayerCountUpdater" }, T.Names(idx.Search(T.Req("PlCUp")), ResultCategory.Symbol).ToArray().Take(2));
        }

        [Fact]
        public void UePrefix_ActorFindsAActor()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var types = T.Names(idx.Search(T.Req("Actor")), ResultCategory.Type);
            Assert.Equal("AActor", types.First());
            Assert.Contains("UActorComponent", types);
        }

        [Fact]
        public void ShortPatterns_FindSubstringsWhenFewStrongMatches()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            // "wn" occurs only mid-word (APawn): found by the fallback scan
            Assert.Contains("APawn", T.Names(idx.Search(T.Req("wn")), ResultCategory.Type));
            Assert.Contains("APawn", T.Names(idx.Search(T.Req("P")), ResultCategory.Type));
        }

        [Fact]
        public void ContainerFilter()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var r = idx.Search(T.Req("AActor::Tick"));
            var syms = r.Hits.Where(h => h.Category == ResultCategory.Symbol).Select(h => h.Symbol).ToList();
            Assert.Equal(2, syms.Count);
            Assert.All(syms, s => Assert.Equal("Tick", s.Name));
            Assert.Equal(new[] { "AActor", "UE::Detail::AActor" }, syms.Select(s => s.Container).OrderBy(x => x));

            var r2 = idx.Search(new SearchRequest { Pattern = "Tick", Container = "APawn", IncludeNonProject = true });
            Assert.Equal(new[] { "APawn" }, r2.Hits.Where(h => h.Category == ResultCategory.Symbol).Select(h => h.Symbol.Container));
        }

        [Fact]
        public void NonProjectFiltering()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var projOnly = idx.Search(T.Req("Thing", nonProject: false));
            var names = T.Names(projOnly, ResultCategory.Type);
            Assert.Contains("UProjectThing", names);
            Assert.DoesNotContain("UEngineThing", names);
            Assert.True(projOnly.NonProjectHitCount >= 1);

            var all = idx.Search(T.Req("Thing", nonProject: true));
            Assert.Contains("UEngineThing", T.Names(all, ResultCategory.Type));
            Assert.Equal(0, all.NonProjectHitCount);
            // project items rank above engine items of the same match quality
            var types = T.Names(all, ResultCategory.Type);
            Assert.True(types.IndexOf("UProjectThing") < types.IndexOf("UEngineThing"));
        }

        [Fact]
        public void RequireUe()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var r = idx.Search(new SearchRequest { Pattern = "ProjectHelper", RequireUe = UeFlags.UFunction, IncludeNonProject = true });
            Assert.Equal(new[] { "ProjectHelper" }, T.Names(r, ResultCategory.Symbol));
        }

        [Fact]
        public void RecentPaths_Boost()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var a = idx.Search(new SearchRequest { Pattern = "RecentThing", IncludeNonProject = true, RecentPaths = new[] { "/proj/Source/RecentB.h" } });
            Assert.Equal("/proj/Source/RecentB.h", a.Hits.First(h => h.Category == ResultCategory.Symbol).Symbol.Location.FilePath);
            var b = idx.Search(new SearchRequest { Pattern = "RecentThing", IncludeNonProject = true, RecentPaths = new[] { @"\PROJ\Source\RecentA.h" } });
            Assert.Equal("/proj/Source/RecentA.h", b.Hits.First(h => h.Category == ResultCategory.Symbol).Symbol.Location.FilePath);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Files(bool asDelta)
        {
            using var dir = new TempDir();
            using var idx = Build(dir, asDelta);
            var r = idx.Search(new SearchRequest { Pattern = "rank", IncludeNonProject = true, IncludeTypes = false, IncludeSymbols = false });
            Assert.Equal(new[] { "Ranking.h" }, T.Names(r, ResultCategory.File));
            Assert.Equal("/proj/Source/Ranking.h", r.Hits[0].File.Path);
            var r2 = idx.Search(new SearchRequest { Pattern = "ActCom", IncludeNonProject = false, IncludeTypes = false, IncludeSymbols = false });
            Assert.Empty(r2.Hits);
            Assert.Equal(1, r2.NonProjectHitCount);
        }

        [Fact]
        public void Wildcards()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var names = T.Names(idx.Search(T.Req("Player*Update")), ResultCategory.Symbol);
            Assert.Contains("PlayerCameraUpdate", names);
            Assert.Contains("PlayerCountUpdater", names);
        }

        [Fact]
        public void MaxResultsPerCategory_AndDedup()
        {
            using var dir = new TempDir();
            using var idx = T.Open(dir.Path);
            var files = Enumerable.Range(0, 300).Select(i => T.F($"/p/F{i}.h", ItemOrigin.Project,
                T.D("Widget" + i, SymbolKind.Class),
                T.D("Draw", SymbolKind.Method, "SWidget"))).ToArray();
            idx.ReplaceBase(SegmentKind.Project, files);
            var r = idx.Search(T.Req("Widget", max: 20));
            Assert.Equal(20, r.Hits.Count(h => h.Category == ResultCategory.Type));
            Assert.Equal("Widget0", r.Hits.First(h => h.Category == ResultCategory.Type).Symbol.Name);
            // 300 declarations of SWidget::Draw collapse into one result
            Assert.Single(idx.Search(T.Req("Draw")).Hits, h => h.Category == ResultCategory.Symbol);
        }

        [Fact]
        public void Cancellation()
        {
            using var dir = new TempDir();
            using var idx = Build(dir, asDelta: true);
            var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => idx.Search(T.Req("Actor"), cts.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => idx.FindByName("Tick", null, cts.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => idx.FindOccurrences("Tick", cts.Token).ToList());
            Assert.ThrowsAny<OperationCanceledException>(() => idx.ListFiles(cts.Token).ToList());
            Assert.ThrowsAny<OperationCanceledException>(() => idx.Compact(cts.Token));
            Assert.Equal(3, idx.Stats.DeltaFileCount); // compaction aborted, delta intact
        }

        [Fact]
        public void EmptyPattern_ReturnsNothing()
        {
            using var dir = new TempDir();
            using var idx = Build(dir);
            var r = idx.Search(T.Req(""));
            Assert.Empty(r.Hits);
            Assert.True(r.IndexReady);
        }
    
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Tolerant_FindsTyposAndLettersInOrder(bool asDelta)
        {
            using var dir = new TempDir();
            var idx = T.Open(dir.Path);
            var engine = new[]
            {
                T.F("/ue/Engine/Components.h", ItemOrigin.Engine,
                    T.D("UMeshComponent", SymbolKind.Class, ue: UeFlags.UClass),
                    T.D("UHitMetaData", SymbolKind.Class, ue: UeFlags.UClass),
                    T.D("UPakMountExt", SymbolKind.Class),
                    T.D("UMediaPlayer", SymbolKind.Class)),
            };
            if (asDelta)
            {
                idx.ReplaceBase(SegmentKind.Engine, Array.Empty<FileSymbols>());
                foreach (var f in engine) idx.Update(f);
            }
            else idx.ReplaceBase(SegmentKind.Engine, engine);
            using (idx)
            {
                // without tolerance a swapped letter finds nothing
                Assert.Empty(T.Names(idx.Search(T.Req("Umehs")), ResultCategory.Type));
                var req = T.Req("Umehs");
                req.Tolerant = true;
                Assert.Equal("UMeshComponent", T.Names(idx.Search(req), ResultCategory.Type).First());
                var sub = T.Req("umcmp");
                sub.Tolerant = true;
                Assert.Equal(new[] { "UMeshComponent" }, T.Names(idx.Search(sub), ResultCategory.Type));
                // typo of the name without its UE prefix
                var stripped = T.Req("Mehscomp");
                stripped.Tolerant = true;
                Assert.Contains("UMeshComponent", T.Names(idx.Search(stripped), ResultCategory.Type));
            }
        }
        private static SymbolIndex BuildOverloads(TempDir dir, bool asDelta)
        {
            var idx = T.Open(dir.Path);
            var project = new[]
            {
                T.F("/proj/Source/Panel.h", ItemOrigin.Project,
                    T.D("AddMissingCategory", SymbolKind.Method, "FPanel", line: 10, sig: "void AddMissingCategory(FName Category, bool bSort = true)"),
                    T.D("AddMissingCategory", SymbolKind.Method, "FPanel", line: 11, sig: "void AddMissingCategory(ESPLEInstanceFilter Filter)"),
                    T.D("AddMissingCategory", SymbolKind.Field, "FOther", line: 12),
                    T.D("AddMissingCategoryName", SymbolKind.Method, "FPanel", line: 13, sig: "void AddMissingCategoryName()")),
                T.F("/proj/Source/Panel.cpp", ItemOrigin.Project,
                    T.D("AddMissingCategory", SymbolKind.Method, "FPanel", line: 40, def: true, sig: "void FPanel::AddMissingCategory(FName Category, bool bSort)"),
                    T.D("AddMissingCategory", SymbolKind.Method, "FPanel", line: 50, def: true, sig: "void FPanel::AddMissingCategory(ESPLEInstanceFilter Filter)")),
            };
            if (asDelta)
            {
                idx.ReplaceBase(SegmentKind.Project, Array.Empty<FileSymbols>());
                foreach (var f in project) idx.Update(f);
            }
            else idx.ReplaceBase(SegmentKind.Project, project);
            return idx;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ParameterHintsRankOverloadsAndKeepThemApart(bool asDelta)
        {
            using var dir = new TempDir();
            using var idx = BuildOverloads(dir, asDelta);

            // no hints: overloads are still separate entries (v0.12.1), each with its declaration and definition collapsed
            var plain = idx.Search(T.Req("AddMissingCategory")).Hits.Where(h => h.Symbol.Name == "AddMissingCategory").ToList();
            Assert.Equal(2, plain.Count(h => h.Symbol.Container == "FPanel" && h.Symbol.Kind == SymbolKind.Method));

            var req = T.Req("AddMissingCategory");
            req.ParameterHints = new[] { "ESPLEInstanceFilte" };
            req.PreferCallable = true;
            var hits = idx.Search(req).Hits;
            Assert.Contains("ESPLEInstanceFilter", hits[0].Symbol.Signature);
            // both overloads listed, declaration and definition of each collapsed
            Assert.Equal(2, hits.Count(h => h.Symbol.Name == "AddMissingCategory" && h.Symbol.Container == "FPanel"));
            // the hint never filters: the field and the longer name are still there
            Assert.Contains(hits, h => h.Symbol.Kind == SymbolKind.Field);
            Assert.Contains(hits, h => h.Symbol.Name == "AddMissingCategoryName");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SameNameInSeveralFilesIsListedPerDefiningFile(bool asDelta)
        {
            using var dir = new TempDir();
            using var idx = T.Open(dir.Path);
            var files = new[]
            {
                // a static helper with the same name in three .cpp files: three different functions
                T.F("/p/A.cpp", ItemOrigin.Project, T.D("ResolveSlot", SymbolKind.Function, def: true, sig: "static int32 ResolveSlot(int32 Index)")),
                T.F("/p/B.cpp", ItemOrigin.Project, T.D("ResolveSlot", SymbolKind.Function, def: true, sig: "static int32 ResolveSlot(int32 Index)")),
                T.F("/p/C.cpp", ItemOrigin.Project, T.D("ResolveSlot", SymbolKind.Function, def: true, sig: "static int32 ResolveSlot(int32 Index)")),
                // a member: declared in the header, defined once (parameter named differently) → one row
                T.F("/p/Inv.h", ItemOrigin.Project, T.D("ResolveSlotFor", SymbolKind.Method, "UInv", sig: "int32 ResolveSlotFor(const FName& Item, int32 Count = 1)")),
                T.F("/p/Inv.cpp", ItemOrigin.Project, T.D("ResolveSlotFor", SymbolKind.Method, "UInv", def: true, sig: "int32 UInv::ResolveSlotFor(const FName& InItem, int32 Count)")),
                // a macro defined per platform
                T.F("/p/Win.h", ItemOrigin.Project, T.D("RESOLVE_SLOT_MAX", SymbolKind.Macro, def: true)),
                T.F("/p/Linux.h", ItemOrigin.Project, T.D("RESOLVE_SLOT_MAX", SymbolKind.Macro, def: true)),
            };
            if (asDelta)
            {
                idx.ReplaceBase(SegmentKind.Project, Array.Empty<FileSymbols>());
                foreach (var f in files) idx.Update(f);
            }
            else idx.ReplaceBase(SegmentKind.Project, files);

            var hits = idx.Search(T.Req("ResolveSlot")).Hits.Where(h => h.Category == ResultCategory.Symbol).ToList();
            Assert.Equal(new[] { "/p/A.cpp", "/p/B.cpp", "/p/C.cpp" },
                         hits.Where(h => h.Symbol.Name == "ResolveSlot").Select(h => h.Symbol.Location.FilePath).OrderBy(x => x).ToArray());
            Assert.Single(hits, h => h.Symbol.Name == "ResolveSlotFor");
            var macros = idx.Search(T.Req("RESOLVE_SLOT_MAX")).Hits.Where(h => h.Symbol.Name == "RESOLVE_SLOT_MAX").ToList();
            Assert.Equal(2, macros.Count);
        }

        [Fact]
        public void ParameterKeyIgnoresParameterNames()
        {
            Assert.Equal("int32,constFString&", Query.SearchExecutor.ParameterKey("void F(int32 X, const FString& Name = TEXT(\"a,b\"))"));
            Assert.Equal(Query.SearchExecutor.ParameterKey("void F(UObject* Outer, TMap<FName, int32> Counts)"),
                         Query.SearchExecutor.ParameterKey("void A::F(UObject* InOuter, TMap<FName, int32> InCounts)"));
            Assert.Equal("int32,bool", Query.SearchExecutor.ParameterKey("void F(int32, bool)"));
            Assert.Equal("", Query.SearchExecutor.ParameterKey("void F()"));
        }

        [Fact]
        public void WrongParameterHintsStillFindTheName()
        {
            using var dir = new TempDir();
            using var idx = BuildOverloads(dir, false);
            var req = T.Req("AddMissingCategory");
            req.ParameterHints = new[] { "NoSuchType" };
            Assert.Contains(idx.Search(req).Hits, h => h.Symbol.Name == "AddMissingCategory");
        }

        [Fact]
        public void CallLikeQueryPutsFunctionsAboveFields()
        {
            using var dir = new TempDir();
            using var idx = BuildOverloads(dir, false);
            var req = T.Req("AddMissingCategory");
            req.PreferCallable = true;
            Assert.Equal(SymbolKind.Method, idx.Search(req).Hits[0].Symbol.Kind);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ExactOnlyReturnsWholeNames(bool asDelta)
        {
            using var dir = new TempDir();
            using var idx = BuildOverloads(dir, asDelta);
            var req = T.Req("AddMissingCategory");
            req.Exact = true;
            var names = T.Names(idx.Search(req));
            Assert.NotEmpty(names);
            Assert.All(names, n => Assert.Equal("AddMissingCategory", n));
        }

        [Fact]
        public void ParameterKeyIgnoresDefaultsAndSpaces()
        {
            Assert.Equal(Query.SearchExecutor.ParameterKey("void Bar(int32 X, bool bY = false) const"),
                         Query.SearchExecutor.ParameterKey("void AFoo::Bar(int32 X,bool bY) const"));
            Assert.NotEqual(Query.SearchExecutor.ParameterKey("void Bar(int32 X)"), Query.SearchExecutor.ParameterKey("void Bar(float X)"));
            Assert.Equal(500, Query.SearchExecutor.HintBonus("ESPLEInstanceFilter Filter", new[] { "espleinstancefilte" }));
            Assert.Equal(0, Query.SearchExecutor.HintBonus("const FMyFilter& F", new[] { "filter" }));
        }
    }
}
