using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UEToVS.Contracts;
using UEToVS.Core.Localization;
using UEToVS.Core.Navigation;
using UEToVS.Core.Query;
using UEToVS.Host.Logic.Localization;
using UEToVS.Host.Logic.Navigation;
using UEToVS.Host.Logic.Search;
using UEToVS.Host.Logic.Unreal;
using Xunit;

namespace UEToVS.Host.Logic.Tests
{
    public class FeatureStringsTests : IDisposable
    {
        private readonly UiLanguage _saved = Loc.Language;

        public void Dispose() => Loc.Language = _saved;

        [Fact]
        public void EveryFeatureStringExistsInBothLanguages()
        {
            var props = typeof(FeatureStrings).GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)).ToArray();
            Loc.Language = UiLanguage.Chinese;
            var zh = props.ToDictionary(p => p.Name, p => (string)p.GetValue(null));
            Loc.Language = UiLanguage.English;
            var en = props.ToDictionary(p => p.Name, p => (string)p.GetValue(null));
            Assert.True(zh.Count > 60);
            foreach (var key in zh.Keys)
            {
                Assert.False(string.IsNullOrWhiteSpace(zh[key]), key);
                Assert.False(string.IsNullOrWhiteSpace(en[key]), key);
                Assert.NotEqual(zh[key], en[key]);
                Assert.DoesNotContain(en[key], c => c >= 0x4E00 && c <= 0x9FFF);
            }
        }
    }

    public class NavigationStateTests
    {
        private static readonly DateTime T = new DateTime(2026, 1, 1);

        [Fact]
        public void JumpThenBackAndForward()
        {
            var s = new NavigationState();
            var a = new CodeLocation("a.cpp", 10, 0);
            var b = new CodeLocation("b.h", 5, 0);
            s.OnCaret(a, T);
            s.RecordJump(null, b, JumpReasons.Search, T);
            using (s.Suppress()) s.OnCaret(b, T); // the jump's own caret move is not recorded twice
            Assert.True(s.History.CanGoBack);
            var back = s.Pick(NavigationStep.Back, b, _ => true);
            Assert.Equal(a, back);
            s.SetLast(back);
            var fwd = s.Pick(NavigationStep.Forward, back, _ => true);
            Assert.Equal(b, fwd);
            Assert.Equal("b.h", s.Recent.Items[0].Path);
        }

        [Fact]
        public void BigCaretMoveIsRecordedSmallIsNot()
        {
            var s = new NavigationState();
            s.Configure(100, 15);
            s.OnCaret(new CodeLocation("a.cpp", 10, 0), T);
            s.OnCaret(new CodeLocation("a.cpp", 12, 0), T);
            Assert.False(s.History.CanGoBack);
            s.OnCaret(new CodeLocation("a.cpp", 200, 0), T);
            Assert.True(s.History.CanGoBack);
        }

        [Fact]
        public void BackSkipsDeletedFiles()
        {
            var s = new NavigationState();
            s.OnCaret(new CodeLocation("gone.cpp", 1, 0), T);
            s.OnCaret(new CodeLocation("kept.cpp", 1, 0), T);
            s.OnCaret(new CodeLocation("cur.cpp", 1, 0), T);
            var target = s.Pick(NavigationStep.Back, new CodeLocation("cur.cpp", 1, 0), p => p != "kept.cpp" ? p != "gone.cpp" : true);
            Assert.Equal("kept.cpp", target.FilePath);
            Assert.Null(s.Pick(NavigationStep.Back, target, p => p != "gone.cpp"));
        }

        [Fact]
        public void EditsAndPersistenceRoundTrip()
        {
            using (var dir = new TempDir())
            {
                var s = new NavigationState();
                s.OnCaret(new CodeLocation("x.cpp", 1, 0), T);
                s.OnEdit(new CodeLocation("x.cpp", 40, 2), "  int a;", T);
                s.OnCaret(new CodeLocation("y.cpp", 1, 0), T);
                s.Save(dir.Path);
                var t = new NavigationState();
                t.Load(dir.Path);
                Assert.Single(t.Edits.Items);
                Assert.True(t.History.CanGoBack);
                Assert.Contains(t.Recent.Items, e => e.Path == "x.cpp" && e.Edited);
                var prev = t.Pick(NavigationStep.PreviousEdit, new CodeLocation("y.cpp", 1, 0), _ => true);
                Assert.Equal(40, prev.Line);
            }
        }
    }

    public class SearchEverywhereModelTests
    {
        private static SearchHit Sym(string name, ResultCategory cat, int score, UeFlags ue = UeFlags.None, ItemOrigin origin = ItemOrigin.Project,
                                     Contracts.SymbolKind kind = Contracts.SymbolKind.Class) =>
            new SearchHit
            {
                Category = cat,
                Score = score,
                Highlights = new[] { 0, 1 },
                Symbol = new SymbolInfo { Name = name, Kind = kind, Ue = ue, Origin = origin, Location = new SourceLocation { FilePath = "/p/" + name + ".h", Line = 9, Column = 6 } },
            };

        private static SearchHit File(string path, int score, ItemOrigin origin = ItemOrigin.Project) =>
            new SearchHit { Category = ResultCategory.File, Score = score, File = new FileItem { Path = path, Name = Path.GetFileName(path), RelativePath = path.TrimStart('/'), Origin = origin } };

        [Fact]
        public void TabsAreInTheRequestedOrder()
        {
            Assert.Equal(new[] { SearchTab.All, SearchTab.Types, SearchTab.Symbols, SearchTab.Files, SearchTab.Text, SearchTab.Assets, SearchTab.Actions }, SearchEverywhereModel.Tabs);
            Assert.Equal(SearchTab.Files, SearchEverywhereModel.TabFromId(SearchEverywhereModel.TabId(SearchTab.Files)));
        }

        [Fact]
        public void PrefixOverridesTab()
        {
            Assert.Equal(SearchTab.Types, SearchEverywhereModel.EffectiveTab(SearchQuery.Parse("/types Actor"), SearchTab.All));
            Assert.Equal(SearchTab.Text, SearchEverywhereModel.EffectiveTab(SearchQuery.Parse("/text foo"), SearchTab.Files));
            var prefixes = SearchEverywhereModel.PrefixRows("/t");
            Assert.Contains(prefixes.Rows, r => r.Title == "/types");
            Assert.Contains(prefixes.Rows, r => r.Title == "/text"); // v0.13.0: the Text tab exists
        }

        // ---- v0.13.0 "Text" tab

        [Fact]
        public void TextTab_TakesTheInputAsTyped()
        {
            // on the Text tab nothing is a name pattern: "a::b(", ":120" and paths are just text
            foreach (string raw in new[] { "Foo::Bar(", ":120", "Engine/Source", "\"quoted\"", "if (x == 3)" })
            {
                Assert.True(TextSearchModel.IsTextQuery(raw, SearchQuery.Parse(raw), SearchTab.Text), raw);
                Assert.Equal(raw, TextSearchModel.TextOf(raw));
                Assert.False(TextSearchModel.IsTextQuery(raw, SearchQuery.Parse(raw), SearchTab.All), raw);
            }
            Assert.True(TextSearchModel.IsTextQuery("/text  two  spaces ", SearchQuery.Parse("/text  two  spaces "), SearchTab.All));
            Assert.Equal(" two  spaces ", TextSearchModel.TextOf("/text  two  spaces ")); // blanks are part of the text
            Assert.Equal(string.Empty, TextSearchModel.TextOf("/text"));
            Assert.Equal("/textual", TextSearchModel.TextOf("/textual"));
            // another tab's prefix and the prefix list still work from the Text tab
            Assert.False(TextSearchModel.IsTextQuery("/types Actor", SearchQuery.Parse("/types Actor"), SearchTab.Text));
            Assert.False(TextSearchModel.IsTextQuery("/", SearchQuery.Parse("/"), SearchTab.Text));

            var req = TextSearchModel.BuildRequest("abc", new SearchOptions { IncludeNonProject = true, MaxResultsPerCategory = 77 }, matchCase: true, wholeWord: false);
            Assert.True(req.MatchCase && req.IncludeNonProject && !req.WholeWord);
            Assert.Equal(77, req.MaxResults);
        }

        [Fact]
        public void TextTab_RowsAndStatus()
        {
            // the directory separators of the machine the test runs on, like real paths have
            string root = Path.Combine(Path.GetTempPath(), "p");
            var o = new SearchOptions { ProjectRoot = root };
            var resp = new TextSearchResponse { FilesWithHits = 2 };
            resp.Hits.Add(new TextSearchHit { FilePath = Path.Combine(root, "Source", "A.cpp"), Origin = ItemOrigin.Project, Line = 11, Column = 9, Length = 4, Preview = "Super::Tick(Dt);", PreviewColumn = 7 });
            resp.Hits.Add(new TextSearchHit { FilePath = "/e/Engine/Actor.cpp", Origin = ItemOrigin.Engine, Line = 0, Column = 0, Length = 4, Preview = "Tick", PreviewColumn = 0 });
            var set = TextSearchModel.BuildRows(resp, o);
            Assert.Equal(2, set.Rows.Count);
            var row = set.Rows[0];
            Assert.Equal(SearchRowKind.Text, row.Kind);
            Assert.Equal("Super::Tick(Dt);", row.Title);
            Assert.Equal(new[] { 7, 4 }, row.Highlights);
            Assert.Equal("A.cpp:12", row.Right);
            Assert.Equal("Source", row.Detail);
            Assert.Equal(11, row.Line);
            Assert.Equal(9, row.Column);
            Assert.Equal(4, row.MatchLength);
            Assert.False(row.IsNonProject);
            Assert.True(set.Rows[1].IsNonProject);
            Assert.Equal(2, set.TabCounts[SearchEverywhereModel.TabId(SearchTab.Text)]);
            Assert.Equal(1, SearchEverywhereModel.EngineRowCount(set) + 1); // text rows are not name matches

            Assert.Equal(FeatureStrings.TextSummary(2, 2), TextSearchModel.StatusFor(resp, o, false));
            resp.Truncated = true;
            resp.NonProjectCandidates = 12;
            string status = TextSearchModel.StatusFor(resp, o, false);
            Assert.Contains(FeatureStrings.TextTruncated(2), status);
            Assert.Contains(FeatureStrings.TextMoreNonProject(12), status);
            Assert.Contains(FeatureStrings.TextIndexBuilding(3, 9), TextSearchModel.StatusFor(new TextSearchResponse { State = TextIndexState.Building, FilesDone = 3, FilesTotal = 9 }, o, false));
            Assert.Equal(FeatureStrings.TextIndexDisabled, TextSearchModel.StatusFor(new TextSearchResponse { State = TextIndexState.Disabled }, o, false));
            Assert.Equal(FeatureStrings.TextTooShort, TextSearchModel.StatusFor(new TextSearchResponse { TooShort = true }, o, false));

            var nothingInProject = new TextSearchResponse { NonProjectCandidates = 4 };
            Assert.True(TextSearchModel.ShouldFallBackToNonProject(o, nothingInProject));
            Assert.False(TextSearchModel.ShouldFallBackToNonProject(new SearchOptions { IncludeNonProject = true }, nothingInProject));
            Assert.False(TextSearchModel.ShouldFallBackToNonProject(o, resp));

            // nothing by name: the other tabs offer the Text tab
            var empty = new SearchRowSet();
            SearchEverywhereModel.AddSuggestions(empty, SearchTab.Symbols, o);
            Assert.Contains(empty.Rows, r => r.TargetTab == SearchTab.Text);
            Assert.Empty(SearchEverywhereModel.EmptyRows(SearchTab.Text, new SearchOptions { RecentPaths = new[] { "/x/a.h" } }, _ => true).Rows);
        }

        [Fact]
        public void RequestFollowsTabAndFileLikeQuery()
        {
            var o = new SearchOptions { RecentPaths = new[] { "/a.h" } };
            var r = SearchEverywhereModel.BuildRequest(SearchQuery.Parse("Foo.cpp"), SearchTab.All, o);
            Assert.True(r.IncludeFiles);
            Assert.False(r.IncludeSymbols);
            Assert.Equal("/a.h", r.RecentPaths[0]);
            var t = SearchEverywhereModel.BuildRequest(SearchQuery.Parse("Tick"), SearchTab.Symbols, new SearchOptions { OnlyReflected = true });
            Assert.False(t.IncludeTypes);
            Assert.Equal(UeFlags.UFunction | UeFlags.UProperty, t.RequireUe);
            Assert.True(SearchEverywhereModel.BuildRequest(SearchQuery.Parse("BP"), SearchTab.Assets, o).IncludeAssets);
        }

        [Fact]
        public void AllTabGroupsByBestScoreAndAddsMore()
        {
            var resp = new SearchResponse { IndexReady = true };
            for (int i = 0; i < 10; i++) resp.Hits.Add(File("/Source/F" + i + ".cpp", 100 - i));
            resp.Hits.Add(Sym("AActor", ResultCategory.Type, 500, UeFlags.UClass));
            var set = SearchEverywhereModel.BuildRows(SearchQuery.Parse("a"), SearchTab.All, resp, new SearchOptions(), null);
            Assert.Equal(SearchRowKind.Header, set.Rows[0].Kind);
            Assert.Equal(SearchTab.Types, set.Rows[0].TargetTab);
            Assert.Equal("UCLASS", set.Rows[1].Badges[0].Key);
            Assert.Equal(SearchRowKind.More, set.Rows.Last().Kind);
            Assert.Equal(SearchEverywhereModel.AllTabGroupSize, set.Rows.Count(r => r.Kind == SearchRowKind.File));
            Assert.Equal(10, set.TabCounts["files"]);
        }

        [Fact]
        public void PastedCallSendsTheNameWithParameterHints()
        {
            var q = SearchQuery.Parse("AddMissingCategory(ESPLEInstanceFilte");
            var r = SearchEverywhereModel.BuildRequest(q, SearchTab.All, new SearchOptions());
            Assert.Equal("AddMissingCategory", r.Pattern);
            Assert.Equal(new[] { "ESPLEInstanceFilte" }, r.ParameterHints);
            Assert.True(r.PreferCallable);
            Assert.True(r.IncludeSymbols);
            Assert.False(r.Tolerant);
            Assert.Null(SearchEverywhereModel.BuildRequest(SearchQuery.Parse("Tick"), SearchTab.All, new SearchOptions()).ParameterHints);
            Assert.True(SearchEverywhereModel.BuildRequest(SearchQuery.Parse("\"Tick\""), SearchTab.All, new SearchOptions()).Exact);
        }

        [Fact]
        public void AttemptsRelaxOnlyAfterTheTypedQuery()
        {
            var plain = SearchEverywhereModel.Attempts(SearchQuery.Parse("Tick"));
            Assert.Equal(2, plain.Count);
            Assert.False(plain[0].Tolerant);
            Assert.Null(plain[0].Note);
            Assert.True(plain[1].Tolerant);
            Assert.NotNull(plain[1].Note);

            var qualified = SearchEverywhereModel.Attempts(SearchQuery.Parse("AMyActor::GetActorLocation("));
            Assert.Equal(SearchEverywhereModel.MaxAttempts, qualified.Count);
            Assert.Equal("AMyActor", qualified[0].Query.Container);
            Assert.Null(qualified[1].Query.Container);
            Assert.Contains("GetActorLocation", qualified[1].Note);
            Assert.True(qualified[2].Tolerant);
            Assert.True(SearchEverywhereModel.BuildRequest(qualified[2].Query, SearchTab.All, new SearchOptions(), qualified[2].Tolerant).Tolerant);

            Assert.Single(SearchEverywhereModel.Attempts(SearchQuery.Parse("\"Tick\"")));  // exact is never relaxed
            Assert.Single(SearchEverywhereModel.Attempts(SearchQuery.Parse("ab")));          // too short for typos
        }

        [Fact]
        public void RelaxedAttemptExplainsItselfAboveTheRows()
        {
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(Sym("Tick", ResultCategory.Symbol, 10, kind: Contracts.SymbolKind.Method));
            var attempt = SearchEverywhereModel.Attempts(SearchQuery.Parse("AFoo::Tick"))[1];
            var set = SearchEverywhereModel.BuildRows(attempt.Query, SearchTab.Symbols, resp, new SearchOptions(), null);
            Assert.Equal(1, SearchEverywhereModel.EngineRowCount(set));
            SearchEverywhereModel.AddNote(set, attempt);
            Assert.Equal(SearchRowKind.Hint, set.Rows[0].Kind);
            Assert.False(set.Rows[0].IsSelectable);
            Assert.Equal(1, SearchEverywhereModel.EngineRowCount(set));
        }

        [Fact]
        public void NothingFoundOffersTheAllTabAndNamesTheFilter()
        {
            var set = SearchEverywhereModel.BuildRows(SearchQuery.Parse("Zzz"), SearchTab.Symbols, new SearchResponse(), new SearchOptions(), null);
            SearchEverywhereModel.AddSuggestions(set, SearchTab.Symbols, new SearchOptions { OnlyReflected = true });
            Assert.Equal(SearchRowKind.Hint, set.Rows[0].Kind);
            Assert.Equal(SearchTab.All, set.Rows[1].TargetTab);
            var all = new SearchRowSet();
            SearchEverywhereModel.AddSuggestions(all, SearchTab.All, new SearchOptions());
            Assert.Equal(SearchTab.Text, Assert.Single(all.Rows).TargetTab); // v0.13.0: no name matches, the text may still occur in the code
        }

        [Fact]
        public void FunctionRowsShowTheirParameters()
        {
            var hit = Sym("Bar", ResultCategory.Symbol, 10, kind: Contracts.SymbolKind.Method);
            hit.Symbol.Container = "UFoo";
            hit.Symbol.Signature = "virtual void Bar(int32 X, bool bY = false) const";
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(hit);
            var set = SearchEverywhereModel.BuildRows(SearchQuery.Parse("Bar"), SearchTab.Symbols, resp, new SearchOptions(), null);
            Assert.StartsWith("(int32 X, bool bY = false)  UFoo", set.Rows[0].Detail);
            // other popups (file structure …) keep their rows as they were
            Assert.StartsWith("UFoo", SearchEverywhereModel.FromSymbol(hit, null, false).Detail);
            Assert.Null(SearchEverywhereModel.ParameterText(Sym("AActor", ResultCategory.Type, 1).Symbol));
        }

        [Fact]
        public void PastedAbsolutePathPutsThatFileFirstAndOpensUnindexedFiles()
        {
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(File("D:/Other/Foo.cpp", 900));
            resp.Hits.Add(File("D:/Proj/Source/Foo.cpp", 100));
            var q = SearchQuery.Parse(@"D:\Proj\Source\Foo.cpp(12,3): error C2065: x");
            var set = SearchEverywhereModel.BuildRows(q, SearchTab.Files, resp, new SearchOptions { FileExists = _ => false }, null);
            Assert.Equal("D:/Proj/Source/Foo.cpp", set.Rows[0].FilePath);
            Assert.Equal(11, set.Rows[0].Line);

            var missing = SearchQuery.Parse(@"D:\Elsewhere\Bar.cpp:7");
            var none = SearchEverywhereModel.BuildRows(missing, SearchTab.Files, new SearchResponse(), new SearchOptions { FileExists = _ => false }, null);
            Assert.Empty(none.Rows);
            var onDisk = SearchEverywhereModel.BuildRows(missing, SearchTab.Files, new SearchResponse(), new SearchOptions { FileExists = _ => true }, null);
            Assert.Equal(@"D:\Elsewhere\Bar.cpp", onDisk.Rows[0].FilePath);
            Assert.Equal(6, onDisk.Rows[0].Line);
        }

        [Fact]
        public void PastedAssetPathSearchesAssetsAndPutsThatAssetFirst()
        {
            var q = SearchQuery.Parse("/Game/UI/WBP_Main.WBP_Main_C");
            Assert.True(SearchEverywhereModel.BuildRequest(q, SearchTab.All, new SearchOptions()).IncludeAssets);
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(new SearchHit { Category = ResultCategory.Asset, Score = 900, Asset = new AssetItem { Name = "WBP_Main", ObjectPath = "/Game/Old/WBP_Main.WBP_Main" } });
            resp.Hits.Add(new SearchHit { Category = ResultCategory.Asset, Score = 100, Asset = new AssetItem { Name = "WBP_Main", ObjectPath = "/Game/UI/WBP_Main.WBP_Main" } });
            var set = SearchEverywhereModel.BuildRows(q, SearchTab.Assets, resp, new SearchOptions(), null);
            Assert.Equal("/Game/UI/WBP_Main.WBP_Main", set.Rows[0].Asset.ObjectPath);
        }

        [Fact]
        public void ColonLineGoesToTheCurrentFile()
        {
            var q = SearchQuery.Parse(":120:8");
            var set = SearchEverywhereModel.LineRows(q, new SearchOptions { CurrentFile = "/p/Foo.cpp" });
            var row = Assert.Single(set.Rows);
            Assert.Equal("/p/Foo.cpp", row.FilePath);
            Assert.Equal(119, row.Line);
            Assert.Equal(7, row.Column);
            Assert.Empty(SearchEverywhereModel.LineRows(q, new SearchOptions()).Rows);
        }

        [Fact]
        public void LineSuffixJumpsToLine()
        {
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(File("/Source/Foo.cpp", 10));
            var set = SearchEverywhereModel.BuildRows(SearchQuery.Parse("Foo.cpp:120:8"), SearchTab.Files, resp, new SearchOptions(), null);
            Assert.Equal(119, set.Rows[0].Line);
            Assert.Equal(7, set.Rows[0].Column);
        }

        [Fact]
        public void PathFragmentsFilterFiles()
        {
            Assert.True(SearchEverywhereModel.MatchesFragments("Engine/Source/Runtime/Renderer/Private/SceneRendering.cpp", new[] { "Eng", "Ren" }));
            Assert.False(SearchEverywhereModel.MatchesFragments("Engine/Source/Runtime/Core/Foo.cpp", new[] { "Ren" }));
        }

        [Fact]
        public void ReflectedFilterKeepsUeTypesOnly()
        {
            var resp = new SearchResponse { IndexReady = true };
            resp.Hits.Add(Sym("AActor", ResultCategory.Type, 10, UeFlags.UClass));
            resp.Hits.Add(Sym("FPlain", ResultCategory.Type, 10));
            var set = SearchEverywhereModel.BuildRows(SearchQuery.Parse("a"), SearchTab.Types, resp, new SearchOptions { OnlyReflected = true }, null);
            Assert.Single(set.Rows);
            Assert.Equal("AActor", set.Rows[0].Title);
        }

        [Fact]
        public void FallbackAndStatus()
        {
            var o = new SearchOptions();
            var empty = new SearchResponse { IndexReady = false, NonProjectHitCount = 3 };
            Assert.True(SearchEverywhereModel.ShouldFallBackToNonProject(o, empty));
            Assert.False(SearchEverywhereModel.ShouldFallBackToNonProject(new SearchOptions { IncludeNonProject = true }, empty));
            string status = SearchEverywhereModel.StatusFor(empty, o, true, new EngineStatus { Phase = IndexPhase.Parsing, FilesParsed = 1, FilesToParse = 4 });
            Assert.Contains("1/4", status);
        }

        [Fact]
        public void FewProjectMatchesAreToppedUpWithNonProject()
        {
            var o = new SearchOptions();
            var all = SearchEverywhereModel.BuildRequest(SearchQuery.Parse("Actor"), SearchTab.All, o);
            // a project file matches, no project code does: the engine's symbols used to stay hidden behind it
            var filesOnly = new SearchResponse { IndexReady = true, NonProjectHitCount = 40 };
            filesOnly.Hits.Add(new SearchHit { Category = ResultCategory.File, Score = 5, File = new FileItem { Path = "/p/MyActor.cpp" } });
            Assert.True(SearchEverywhereModel.ShouldFallBackToNonProject(o, filesOnly, all));

            var few = new SearchResponse { IndexReady = true, NonProjectHitCount = 40 };
            for (int i = 0; i < SearchEverywhereModel.NonProjectTopUpBelow - 1; i++) few.Hits.Add(Sym("AMyActor" + i, ResultCategory.Type, 10));
            Assert.True(SearchEverywhereModel.ShouldFallBackToNonProject(o, few, all));
            few.Hits.Add(Sym("AMyActorLast", ResultCategory.Type, 10));
            Assert.False(SearchEverywhereModel.ShouldFallBackToNonProject(o, few, all)); // the project answers it: one query only
            Assert.False(SearchEverywhereModel.ShouldFallBackToNonProject(o, new SearchResponse { IndexReady = true }, all)); // nothing outside either

            Assert.Contains(FeatureStrings.ToppedUpWithNonProject, SearchEverywhereModel.StatusFor(few, o, true, null, toppedUp: true));
            Assert.Contains(FeatureStrings.ShowingNonProject, SearchEverywhereModel.StatusFor(few, o, true, null));
        }

        [Fact]
        public void SingleTabSaysWhenTheCapWasReached()
        {
            var o = new SearchOptions { MaxResultsPerCategory = 10 };
            var req = SearchEverywhereModel.BuildRequest(SearchQuery.Parse("Get"), SearchTab.Symbols, o);
            var resp = new SearchResponse { IndexReady = true };
            for (int i = 0; i < 9; i++) resp.Hits.Add(Sym("Get" + i, ResultCategory.Symbol, 10));
            Assert.False(SearchEverywhereModel.HitCap(resp, req));
            resp.Hits.Add(Sym("Get9", ResultCategory.Symbol, 10));
            Assert.True(SearchEverywhereModel.HitCap(resp, req));
            Assert.Contains("10", SearchEverywhereModel.StatusFor(resp, o, false, null, cap: 10));
            Assert.Equal(200, new SearchOptions().MaxResultsPerCategory);
        }

        [Fact]
        public void EmptyQueryShowsExistingRecentFiles()
        {
            var set = SearchEverywhereModel.EmptyRows(SearchTab.All, new SearchOptions { RecentPaths = new[] { "/x/a.h", "/x/gone.h" } }, p => p != "/x/gone.h");
            Assert.Equal(2, set.Rows.Count);
            Assert.Equal("a.h", set.Rows[1].Title);
            Assert.Empty(SearchEverywhereModel.EmptyRows(SearchTab.Actions, new SearchOptions { RecentPaths = new[] { "/x/a.h" } }, _ => true).Rows);
        }
    }

    public class IncludeDependencyCheckerTests
    {
        private sealed class FsEnv : IIncludeEnvironment
        {
            private readonly string _root;

            public FsEnv(string root) => _root = root;

            public Task<IReadOnlyList<string>> FindFilesByNameAsync(string fileName, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<string>>(Directory.GetFiles(_root, fileName, SearchOption.AllDirectories));

            public string FindBuildCsForFile(string filePath) => Core.Unreal.ModuleLocator.ForFileSystem().FindBuildCs(filePath);

            public Task<string> FindBuildCsForModuleAsync(string module, CancellationToken ct) =>
                Task.FromResult(Directory.GetFiles(_root, module + ".Build.cs", SearchOption.AllDirectories).FirstOrDefault());

            public string ReadText(string path) => System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;

            public bool FileExists(string path) => System.IO.File.Exists(path);
        }

        private static string BuildCs(string module, string deps) =>
            "using UnrealBuildTool;\npublic class " + module + " : ModuleRules\n{\n    public " + module + "(ReadOnlyTargetRules Target) : base(Target)\n    {\n" +
            "        PublicDependencyModuleNames.AddRange(new string[] { " + deps + " });\n    }\n}\n";

        [Fact]
        public async Task FindsMissingModuleAndFixesBuildCs()
        {
            using (var d = new TempDir())
            {
                string game = d.File("Source/Game/Game.Build.cs", BuildCs("Game", "\"Core\""));
                d.File("Source/Core/Core.Build.cs", BuildCs("Core", ""));
                d.File("Source/Core/Public/CoreMinimal.h");
                d.File("Source/GameplayTags/GameplayTags.Build.cs", BuildCs("GameplayTags", "\"Core\""));
                d.File("Source/GameplayTags/Classes/GameplayTagContainer.h");
                string cpp = d.File("Source/Game/Private/Foo.cpp", "#include \"CoreMinimal.h\"\n#include \"GameplayTagContainer.h\"\n#include \"Foo.generated.h\"\n");

                var includes = IncludeDependencyChecker.ParseIncludes(System.IO.File.ReadAllText(cpp));
                Assert.Equal(3, includes.Count);
                var missing = await IncludeDependencyChecker.CheckAsync(cpp, includes, new FsEnv(d.Path), CancellationToken.None);
                var m = Assert.Single(missing);
                Assert.Equal("GameplayTags", m.Module);
                Assert.Equal("Game", m.OwnerModule);
                Assert.Equal(1, m.Line);

                var (text, added) = IncludeDependencyChecker.ApplyToText(game, System.IO.File.ReadAllText(game), new[] { "GameplayTags" }, false);
                Assert.Equal(new[] { "GameplayTags" }, added);
                Assert.Contains("PrivateDependencyModuleNames", text);
                System.IO.File.WriteAllText(game, text);
                Assert.Empty(await IncludeDependencyChecker.CheckAsync(cpp, includes, new FsEnv(d.Path), CancellationToken.None));
            }
        }

        [Fact]
        public async Task PublicDependencyOfDependencyIsVisible()
        {
            using (var d = new TempDir())
            {
                d.File("Source/Game/Game.Build.cs", BuildCs("Game", "\"Engine\""));
                d.File("Source/Engine/Engine.Build.cs", BuildCs("Engine", "\"CoreUObject\""));
                d.File("Source/CoreUObject/CoreUObject.Build.cs", BuildCs("CoreUObject", ""));
                d.File("Source/CoreUObject/Public/UObject/Object.h");
                string cpp = d.File("Source/Game/Private/Bar.cpp", "#include \"UObject/Object.h\"\n");
                var missing = await IncludeDependencyChecker.CheckAsync(cpp, IncludeDependencyChecker.ParseIncludes(System.IO.File.ReadAllText(cpp)), new FsEnv(d.Path), CancellationToken.None);
                Assert.Empty(missing);
            }
        }
    }
}
