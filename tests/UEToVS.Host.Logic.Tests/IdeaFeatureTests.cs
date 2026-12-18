using System.Collections.Generic;
using System.IO;
using System.Linq;
using UEToVS.Contracts;
using UEToVS.Core.Query;
using UEToVS.Host.Logic.Editing;
using UEToVS.Host.Logic.Navigation;
using UEToVS.Host.Logic.Search;
using Xunit;

namespace UEToVS.Host.Logic.Tests
{
    /// <summary>v0.12.0: the IDEA-style helpers (search memory, inherited members, function / problem stepping, super methods, statement completion, unwrap).</summary>
    public class IdeaFeatureTests
    {
        private static SymbolInfo Sym(string name, string container, SymbolKind kind, int line, string file = @"C:\P\Source\A.h", string signature = null, bool definition = false) =>
            new SymbolInfo { Name = name, Container = container, Kind = kind, Signature = signature, IsDefinition = definition, Location = new SourceLocation { FilePath = file, Line = line, Column = 4 } };

        private static SearchHit Hit(SymbolInfo s, int score) => new SearchHit { Category = ResultCategory.Symbol, Score = score, Symbol = s, Highlights = new int[0] };

        // ---------------------------------------------------------------- search: remembered pick

        [Fact]
        public void TheResultOpenedForAnInputGoesFirstNextTime()
        {
            var memory = new SearchPickMemory();
            var q = SearchQuery.Parse("Tick");
            var resp = new SearchResponse
            {
                IndexReady = true,
                Hits =
                {
                    Hit(Sym("Tick", "AActor", SymbolKind.Method, 10), 900),
                    Hit(Sym("TickComponent", "UActorComponent", SymbolKind.Method, 20, @"C:\P\Source\B.h"), 700),
                    Hit(Sym("TickPhysics", "AMyPawn", SymbolKind.Method, 30, @"C:\P\Source\C.h"), 600),
                },
            };
            var o = new SearchOptions { Picks = memory, PickKey = SearchPickMemory.QueryKey(q) };
            var before = SearchEverywhereModel.BuildRows(q, SearchTab.Symbols, resp, o, null);
            Assert.Equal("Tick", before.Rows[0].Title);

            memory.Record(o.PickKey, before.Rows[2]);
            Assert.True(memory.IsDirty);
            var after = SearchEverywhereModel.BuildRows(q, SearchTab.Symbols, resp, o, null);
            Assert.Equal(new[] { "TickPhysics", "Tick", "TickComponent" }, after.Rows.Select(r => r.Title).ToArray());

            // another input is not affected; the case of the input does not matter
            var other = new SearchOptions { Picks = memory, PickKey = SearchPickMemory.QueryKey(SearchQuery.Parse("Tic")) };
            Assert.Equal("Tick", SearchEverywhereModel.BuildRows(SearchQuery.Parse("Tic"), SearchTab.Symbols, resp, other, null).Rows[0].Title);
            Assert.Equal(o.PickKey, SearchPickMemory.QueryKey(SearchQuery.Parse("tick")));
            Assert.NotEqual(o.PickKey, SearchPickMemory.QueryKey(SearchQuery.Parse("AActor::Tick")));
        }

        [Fact]
        public void PickMemoryKeepsTheMostRecentInputsAndSurvivesSaveLoad()
        {
            var memory = new SearchPickMemory();
            var row = new SearchRow { Kind = SearchRowKind.File, FilePath = @"C:\P\Source\A.cpp" };
            for (int i = 0; i < SearchPickMemory.Capacity + 20; i++) memory.Record("k" + i, row);
            Assert.Equal(SearchPickMemory.Capacity, memory.Count);
            Assert.False(memory.IsPicked("k0", row));   // the oldest were dropped
            Assert.True(memory.IsPicked("k519", row));
            memory.Record("k20", new SearchRow { Kind = SearchRowKind.File, FilePath = @"C:\P\Source\B.cpp" }); // one pick per input: the newer replaces
            Assert.False(memory.IsPicked("k20", row));

            var w = new StringWriter();
            memory.Save(w);
            Assert.False(memory.IsDirty);
            Assert.DoesNotContain("Tick", w.ToString());
            var loaded = new SearchPickMemory();
            loaded.Load(new StringReader(w.ToString() + "garbage line\n\tx\n"));
            Assert.Equal(SearchPickMemory.Capacity, loaded.Count);
            Assert.True(loaded.IsPicked("k519", row));
            Assert.False(loaded.IsPicked("k20", row));

            // nothing to remember: headers, hints, an empty input, ":120"
            Assert.Null(SearchPickMemory.RowKey(new SearchRow { Kind = SearchRowKind.Header }));
            Assert.Null(SearchPickMemory.QueryKey(SearchQuery.Parse("")));
            Assert.Null(SearchPickMemory.QueryKey(SearchQuery.Parse(":120")));
            memory.Record(null, row);
            Assert.Equal(SearchPickMemory.Capacity, memory.Count);
        }

        // ---------------------------------------------------------------- search: inherited members

        [Fact]
        public void TypeQualifiedInputFallsBackToInheritedMembers()
        {
            var q = SearchQuery.Parse("AMyActor::GetActorLoc");
            var req = SearchEverywhereModel.InheritedRequest(q, SearchTab.All);
            Assert.Equal("AMyActor", req.TypeName);
            Assert.Null(req.Container);
            Assert.True(req.IncludeInherited);
            var nested = SearchEverywhereModel.InheritedRequest(SearchQuery.Parse("Game::AMyActor::Tick"), SearchTab.Symbols);
            Assert.Equal("AMyActor", nested.TypeName);
            Assert.Equal("Game", nested.Container);
            Assert.Null(SearchEverywhereModel.InheritedRequest(SearchQuery.Parse("GetActorLoc"), SearchTab.All));      // no type named
            Assert.Null(SearchEverywhereModel.InheritedRequest(q, SearchTab.Files));                                   // no symbols on that tab
            Assert.Null(SearchEverywhereModel.InheritedRequest(SearchQuery.Parse("\"AMyActor::Tick\""), SearchTab.All)); // exact stays exact

            var members = new MembersResponse
            {
                Type = Sym("AMyActor", null, SymbolKind.Class, 5),
                Members =
                {
                    Sym("GetActorLocalThing", "AMyActor", SymbolKind.Method, 12),                                     // its own: the search already looked there
                    Sym("GetActorLocation", "AActor", SymbolKind.Method, 300, @"C:\E\Actor.h", "FVector GetActorLocation() const"),
                    Sym("SetActorLocation", "AActor", SymbolKind.Method, 310, @"C:\E\Actor.h"),
                    Sym("GetName", "UObject", SymbolKind.Method, 40, @"C:\E\Object.h"),
                },
            };
            var set = SearchEverywhereModel.InheritedRows(q, SearchTab.Symbols, members, new SearchOptions(), null);
            Assert.Equal(SearchRowKind.Hint, set.Rows[0].Kind);
            Assert.Contains("AMyActor", set.Rows[0].Title);
            var rows = set.Rows.Where(r => r.Kind == SearchRowKind.Symbol).ToList();
            Assert.Single(rows);
            Assert.Equal("GetActorLocation", rows[0].Title);
            Assert.Equal("AActor", rows[0].Symbol.Container);
            Assert.NotEmpty(rows[0].Highlights);
            Assert.Equal(1, SearchEverywhereModel.EngineRowCount(set));

            // nothing inherited matches: no rows and no hint line
            var none = SearchEverywhereModel.InheritedRows(SearchQuery.Parse("AMyActor::Zzzzqqq"), SearchTab.Symbols, members, new SearchOptions(), null);
            Assert.Equal(0, SearchEverywhereModel.EngineRowCount(none));
            Assert.DoesNotContain(none.Rows, r => r.Kind == SearchRowKind.Hint);
            // a typo in the member name is forgiven only when nothing matches as typed
            var typo = SearchEverywhereModel.InheritedRows(SearchQuery.Parse("AMyActor::GetActorLocatoin"), SearchTab.Symbols, members, new SearchOptions(), null);
            Assert.Equal("GetActorLocation", typo.Rows.Single(r => r.Kind == SearchRowKind.Symbol).Title);
        }

        // ---------------------------------------------------------------- previous / next function

        [Fact]
        public void FunctionStepperStopsAtFunctionDeclarationsOnly()
        {
            var symbols = new[]
            {
                Sym("AMyActor", null, SymbolKind.Class, 3),
                Sym("BeginPlay", "AMyActor", SymbolKind.Method, 10),
                Sym("Health", "AMyActor", SymbolKind.Field, 14),
                Sym("Tick", "AMyActor", SymbolKind.Method, 20),
                Sym("AMyActor", "AMyActor", SymbolKind.Constructor, 30),
            };
            Assert.Equal("Tick", FunctionStepper.Step(symbols, 10, true).Name);
            Assert.Equal("Tick", FunctionStepper.Step(symbols, 15, true).Name);       // the field is not a stop
            Assert.Equal("BeginPlay", FunctionStepper.Step(symbols, 15, false).Name); // inside a body: back to its own start
            Assert.Equal("BeginPlay", FunctionStepper.Step(symbols, 20, false).Name);
            Assert.Equal(30, FunctionStepper.Step(symbols, 25, true).Location.Line);
            Assert.Null(FunctionStepper.Step(symbols, 30, true));
            Assert.Null(FunctionStepper.Step(symbols, 10, false));
            Assert.Null(FunctionStepper.Step(null, 0, true));
        }

        // ---------------------------------------------------------------- super method / method hierarchy

        [Fact]
        public void SuperMethodsWalkTheBasesNearestFirst()
        {
            var hierarchy = new TypeHierarchyResponse
            {
                Root = Sym("AMyCharacter", null, SymbolKind.Class, 1),
                Bases =
                {
                    new TypeHierarchyNode
                    {
                        Symbol = Sym("ACharacter", null, SymbolKind.Class, 1),
                        Children =
                        {
                            new TypeHierarchyNode { Symbol = Sym("APawn", null, SymbolKind.Class, 1), Children = { new TypeHierarchyNode { Symbol = Sym("AActor", null, SymbolKind.Class, 1) } } },
                        },
                    },
                    new TypeHierarchyNode { Symbol = Sym("IMyInterface", null, SymbolKind.Class, 1), Children = { new TypeHierarchyNode { DisplayName = "IUnresolved" } } },
                },
            };
            Assert.Equal(new[] { "ACharacter", "IMyInterface", "APawn", "AActor" }, SuperMethods.Ancestors(hierarchy).Select(s => s.Name).ToArray());
            Assert.Empty(SuperMethods.Ancestors(null));
            Assert.Equal(2, SuperMethods.Ancestors(hierarchy, 2).Count);

            var method = Sym("Jump", "AMyCharacter", SymbolKind.Method, 50, signature: "void Jump(float Scale)");
            var found = new[]
            {
                Sym("Jump", "ACharacter", SymbolKind.Method, 100, signature: "void Jump()"),
                Sym("Jump", "ACharacter", SymbolKind.Method, 101, signature: "void Jump(float Scale)"),
                Sym("Jump", "ACharacter", SymbolKind.Method, 900, @"C:\E\Character.cpp", "void Jump(float Scale)", definition: true),
                Sym("Jump", "UOther", SymbolKind.Method, 7),
                Sym("Jump", "ACharacter", SymbolKind.Field, 8),
            };
            var inType = SuperMethods.InType(found, Sym("ACharacter", null, SymbolKind.Class, 1), method);
            Assert.Single(inType);                 // the declaration with the same number of parameters
            Assert.Equal(101, inType[0].Location.Line);
            Assert.Empty(SuperMethods.InType(found, Sym("APawn", null, SymbolKind.Class, 1), method));

            Assert.Equal(0, SuperMethods.ParameterCount("void F()"));
            Assert.Equal(0, SuperMethods.ParameterCount("void F(void)"));
            Assert.Equal(2, SuperMethods.ParameterCount("void F(int32 A, TMap<FName, int32> B) const"));
            Assert.Equal(-1, SuperMethods.ParameterCount("int32 Health"));

            var rows = SuperMethods.Rows(new[] { inType[0], Sym("Jump", "APawn", SymbolKind.Method, 5, @"C:\E\Pawn.h") }, method,
                                         new[] { Sym("Jump", "AHero", SymbolKind.Method, 9, @"C:\P\Hero.h"), method });
            Assert.Equal(new[] { "APawn", "ACharacter", "AMyCharacter", "AHero" }, rows.Select(r => r.Symbol.Container).ToArray());
            Assert.Equal(new[] { MethodRole.Base, MethodRole.Base, MethodRole.Current, MethodRole.Override }, rows.Select(r => r.Role).ToArray());
        }

        // ---------------------------------------------------------------- next / previous problem

        [Fact]
        public void ProblemStepperPrefersErrorsAndWrapsAround()
        {
            var items = new List<(int, CodeDiagnosticSeverity)>
            {
                (10, CodeDiagnosticSeverity.Warning), (40, CodeDiagnosticSeverity.Error), (70, CodeDiagnosticSeverity.Warning), (90, CodeDiagnosticSeverity.Error),
            };
            Assert.Equal(1, ProblemStepper.Step(items, 0, true));   // the warning at 10 is skipped while there are errors
            Assert.Equal(3, ProblemStepper.Step(items, 40, true));
            Assert.Equal(1, ProblemStepper.Step(items, 90, true));  // wraps to the first
            Assert.Equal(1, ProblemStepper.Step(items, 90, false));
            Assert.Equal(3, ProblemStepper.Step(items, 40, false)); // wraps to the last

            var warnings = new List<(int, CodeDiagnosticSeverity)> { (10, CodeDiagnosticSeverity.Warning), (70, CodeDiagnosticSeverity.Info), (80, CodeDiagnosticSeverity.Warning) };
            Assert.Equal(2, ProblemStepper.Step(warnings, 10, true));
            Assert.Equal(2, ProblemStepper.Step(warnings, 10, false)); // nothing before it: wraps to the last warning (the hint is not a stop)
            Assert.Equal(-1, ProblemStepper.Step(new List<(int, CodeDiagnosticSeverity)>(), 0, true));
            Assert.Equal(-1, ProblemStepper.Step(null, 0, true));
        }

        // ---------------------------------------------------------------- copy reference

        [Fact]
        public void CopyReferenceNamesTheSymbolOrThePlace()
        {
            Assert.Equal("AMyActor::BeginPlay", CopyReferenceText.For(Sym("BeginPlay", "AMyActor", SymbolKind.Method, 3), @"C:\P\Source\A.cpp", @"C:\P", 9));
            Assert.Equal("GEngine", CopyReferenceText.For(Sym("GEngine", null, SymbolKind.Variable, 3), @"C:\P\Source\A.cpp", @"C:\P", 9));
            Assert.Equal("Source/MyGame/A.cpp:10", CopyReferenceText.For(null, @"C:\P\Source\MyGame\A.cpp", @"C:\P\", 9));
            Assert.Equal("Actor.h:1", CopyReferenceText.For(null, @"D:\UE\Engine\Source\Actor.h", @"C:\P", 0)); // outside the project: the name
            Assert.Equal("A.cpp:3", CopyReferenceText.For(null, @"C:\P\A.cpp", null, 2));
            Assert.Null(CopyReferenceText.For(null, null, @"C:\P", 2));
        }

        // ---------------------------------------------------------------- complete statement

        [Theory]
        [InlineData("\tFoo(Bar, Baz", "\tFoo(Bar, Baz);", "semicolon")]
        [InlineData("\tint32 X = Values[Index", "\tint32 X = Values[Index];", "semicolon")]
        [InlineData("\treturn Compute(A, Get(B", "\treturn Compute(A, Get(B));", "semicolon")]
        [InlineData("\tFoo(TEXT(\"a(b\")", "\tFoo(TEXT(\"a(b\"));", "semicolon")]
        public void CompleteStatementClosesBracketsAndAddsTheSemicolon(string line, string expected, string kind)
        {
            var r = StatementCompleter.Complete(line, "\tNext();", "\t", "\n");
            Assert.Equal(expected, r.Text);
            Assert.Equal(expected.Length, r.Caret);
            Assert.Equal(kind, r.Kind);
        }

        [Fact]
        public void CompleteStatementKeepsATrailingCommentBehindTheSemicolon()
        {
            var r = StatementCompleter.Complete("\tCount++ // one more", null, "\t", "\n");
            Assert.Equal("\tCount++; // one more", r.Text);
            Assert.Equal("\tCount++;".Length, r.Caret);
        }

        [Fact]
        public void CompleteStatementGivesBlockHeadersTheirBraces()
        {
            var r = StatementCompleter.Complete("\tif (bReady && Check(X", "\tNext();", "\t", "\r\n");
            Assert.Equal("\tif (bReady && Check(X))\r\n\t{\r\n\t\t\r\n\t}", r.Text);
            Assert.Equal("\tif (bReady && Check(X))\r\n\t{\r\n\t\t".Length, r.Caret);
            Assert.Equal("block", r.Kind);

            var noParens = StatementCompleter.Complete("    while", null, "    ", "\n");
            Assert.Equal("    while ()", noParens.Text);
            Assert.Equal("    while (".Length, noParens.Caret);

            var type = StatementCompleter.Complete("struct FMyData", null, "\t", "\n");
            Assert.Equal("struct FMyData\n{\n\t\n};", type.Text);
            var elseBlock = StatementCompleter.Complete("\telse", null, "\t", "\n");
            Assert.Equal("\telse\n\t{\n\t\t\n\t}", elseBlock.Text);

            // the braces are already below: nothing is added a second time
            var existing = StatementCompleter.Complete("\tfor (int32 i = 0; i < N; ++i)", "\t{", "\t", "\n");
            Assert.Equal("\tfor (int32 i = 0; i < N; ++i)", existing.Text);
            var definition = StatementCompleter.Complete("void AMyActor::BeginPlay()", "{", "\t", "\n");
            Assert.Equal("void AMyActor::BeginPlay()", definition.Text);
        }

        [Theory]
        [InlineData("\tFoo();", "\tFoo();\n\t")]                       // complete already: a new line below
        [InlineData("\t{", "\t{\n\t\t")]                               // one level deeper after a brace
        [InlineData("", "\n")]
        [InlineData("\t// just a comment", "\t// just a comment\n\t")]
        [InlineData("#include \"A.h\"", "#include \"A.h\"\n")]
        [InlineData("\tUPROPERTY(EditAnywhere)", "\tUPROPERTY(EditAnywhere)\n\t")]
        [InlineData("\tGENERATED_BODY()", "\tGENERATED_BODY()\n\t")]
        [InlineData("public:", "public:\n")]
        [InlineData("\tint32 Sum = A +", "\tint32 Sum = A +\n\t")]       // goes on in the next line
        [InlineData("template <typename T>", "template <typename T>\n")]
        public void CompleteStatementOpensANewLineWhenNothingIsMissing(string line, string expected)
        {
            var r = StatementCompleter.Complete(line, null, "\t", "\n");
            Assert.Equal(expected, r.Text);
            Assert.Equal(expected.Length, r.Caret);
            Assert.Equal("newline", r.Kind);
        }

        [Fact]
        public void CompleteStatementLeavesBracketsOfEarlierLinesAlone()
        {
            var r = StatementCompleter.Complete("\t\tSecondArgument)", null, "\t", "\n"); // the "(" is on the line above
            Assert.Equal("\t\tSecondArgument);", r.Text);
        }

        // ---------------------------------------------------------------- unwrap

        private static string Unwrap(string text, string marker, out UnwrapRefusal refusal, out string keyword)
        {
            int caret = text.IndexOf(marker, System.StringComparison.Ordinal);
            var e = Unwrapper.Find(text, caret, out refusal);
            keyword = e?.Keyword;
            return e == null ? null : text.Substring(0, e.Start) + e.Text + text.Substring(e.Start + e.Length);
        }

        [Fact]
        public void UnwrapRemovesTheIfAndKeepsItsStatements()
        {
            string text = "void F()\n{\n\tif (bReady) // why\n\t{\n\t\tFoo();\n\n\t\tBar(1, \"}\");\n\t}\n\tBaz();\n}\n";
            string result = Unwrap(text, "Foo", out var refusal, out string keyword);
            Assert.Equal(UnwrapRefusal.None, refusal);
            Assert.Equal("if", keyword);
            Assert.Equal("void F()\n{\n\tFoo();\n\n\tBar(1, \"}\");\n\tBaz();\n}\n", result);
        }

        [Fact]
        public void UnwrapHandlesLoopsBareBlocksAndWindowsLineEndings()
        {
            string loop = "\tfor (int32 i = 0; i < N; ++i) {\r\n\t\tSum += i;\r\n\t}\r\n";
            Assert.Equal("\tSum += i;\r\n", Unwrap("{\r\n" + loop + "}", "Sum", out _, out string keyword).Substring(3).Replace("}", ""));
            Assert.Equal("for", keyword);

            string bare = "void F()\n{\n\t{\n\t\tFScopeLock Lock(&Mutex);\n\t\tWork();\n\t}\n}\n";
            Assert.Equal("void F()\n{\n\tFScopeLock Lock(&Mutex);\n\tWork();\n}\n", Unwrap(bare, "Work", out _, out keyword));
            Assert.Equal("{}", keyword);

            string nested = "void F()\n{\n\twhile (A)\n\t{\n\t\tif (B)\n\t\t{\n\t\t\tInner();\n\t\t}\n\t}\n}\n";
            Assert.Equal("void F()\n{\n\twhile (A)\n\t{\n\t\tInner();\n\t}\n}\n", Unwrap(nested, "Inner", out _, out keyword)); // the innermost block only
            Assert.Equal("if", keyword);
        }

        [Fact]
        public void UnwrapRemovesThePreprocessorConditionalAroundTheCaret()
        {
            string text = "void F()\n{\n#if WITH_EDITOR\n\tEditorOnly();\n#endif // WITH_EDITOR\n\tAlways();\n}\n";
            Assert.Equal("void F()\n{\n\tEditorOnly();\n\tAlways();\n}\n", Unwrap(text, "EditorOnly", out var refusal, out string keyword));
            Assert.Equal("#if", keyword);
            Assert.Equal(UnwrapRefusal.None, refusal);

            // the block inside the #if is the innermost: it wins; outside any braces the #if around a function goes
            string inner = "#if WITH_EDITOR\nvoid F()\n{\n\tif (A)\n\t{\n\t\tWork();\n\t}\n}\n#endif\n";
            Assert.Equal("#if WITH_EDITOR\nvoid F()\n{\n\tWork();\n}\n#endif\n", Unwrap(inner, "Work", out _, out keyword));
            Assert.Equal("if", keyword);
            Assert.Equal("void F()\n{\n\tif (A)\n\t{\n\t\tWork();\n\t}\n}\n", Unwrap(inner, "void F", out _, out keyword));
            Assert.Equal("#if", keyword);

            // #else belongs to it: refused; an include guard is never touched
            Assert.Null(Unwrap("void F()\n{\n#if A\n\tOne();\n#else\n\tTwo();\n#endif\n}\n", "One", out refusal, out _));
            Assert.Equal(UnwrapRefusal.HasCompanion, refusal);
            Assert.Null(Unwrap("#ifndef MY_H\n#define MY_H\nint32 X;\n#endif\n", "int32", out refusal, out _));
            Assert.Equal(UnwrapRefusal.NoBlock, refusal);
            // "#if" inside a comment is not a directive
            Assert.Null(Unwrap("/*\n#if A\n*/\nint32 X;\n// #endif\n", "int32", out refusal, out _));
        }

        [Theory]
        [InlineData("void F()\n{\n\tWork();\n}\n", "Work", UnwrapRefusal.NotAStatementBlock)]                                   // a function body
        [InlineData("class A\n{\n\tint32 X;\n};\n", "int32", UnwrapRefusal.NotAStatementBlock)]
        [InlineData("void F()\n{\n\tif (A)\n\t{\n\t\tOne();\n\t}\n\telse\n\t{\n\t\tTwo();\n\t}\n}\n", "One", UnwrapRefusal.HasCompanion)]
        [InlineData("void F()\n{\n\tif (A)\n\t{\n\t\tOne();\n\t}\n\telse\n\t{\n\t\tTwo();\n\t}\n}\n", "Two", UnwrapRefusal.HasCompanion)]
        [InlineData("void F()\n{\n\tif (A) { One(); } else if (B)\n\t{\n\t\tTwo();\n\t}\n}\n", "Two", UnwrapRefusal.HasCompanion)]
        [InlineData("void F()\n{\n\tdo\n\t{\n\t\tOne();\n\t} while (A);\n}\n", "One", UnwrapRefusal.HasCompanion)]
        [InlineData("void F()\n{\n\ttry\n\t{\n\t\tOne();\n\t}\n\tcatch (...)\n\t{\n\t\tTwo();\n\t}\n}\n", "Two", UnwrapRefusal.HasCompanion)]
        [InlineData("int32 X = 1;\nint32 Y = 2;\n", "Y", UnwrapRefusal.NoBlock)]
        [InlineData("void F()\n{\n\tauto L = [this]()\n\t{\n\t\tWork();\n\t};\n}\n", "Work", UnwrapRefusal.NotAStatementBlock)]
        public void UnwrapRefusesBlocksThatAreNotPlainStatementBlocks(string text, string marker, UnwrapRefusal expected)
        {
            Assert.Null(Unwrap(text, marker, out var refusal, out _));
            Assert.Equal(expected, refusal);
        }
    }
}
