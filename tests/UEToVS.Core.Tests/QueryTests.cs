using UEToVS.Core.Query;
using Xunit;

namespace UEToVS.Core.Tests
{
    public class QueryTests
    {
        [Fact]
        public void FileWithLineAndColumn()
        {
            var q = SearchQuery.Parse("MyActor.cpp:120:8");
            Assert.Equal("MyActor.cpp", q.Pattern);
            Assert.True(q.LooksLikeFile);
            Assert.Equal(120, q.Line);
            Assert.Equal(8, q.Column);
        }

        [Fact]
        public void QualifiedCpp()
        {
            var q = SearchQuery.Parse("AActor::Tick");
            Assert.Equal("AActor", q.Container);
            Assert.Equal("Tick", q.Pattern);
            Assert.Null(q.Line);
        }

        [Fact]
        public void QualifiedDot()
        {
            var q = SearchQuery.Parse("AActor.Tick");
            Assert.Equal("AActor", q.Container);
            Assert.Equal("Tick", q.Pattern);
        }

        [Fact]
        public void SymbolWithLine()
        {
            var q = SearchQuery.Parse("AActor::Tick:30");
            Assert.Equal("Tick", q.Pattern);
            Assert.Equal(30, q.Line);
        }

        [Fact]
        public void PathFragments()
        {
            var q = SearchQuery.Parse("Engine/Ren/SceneRen");
            Assert.Equal("SceneRen", q.Pattern);
            Assert.Equal(new[] { "Engine", "Ren" }, q.PathFragments);
        }

        [Fact]
        public void PrefixCommand()
        {
            var q = SearchQuery.Parse("/types Actor");
            Assert.Equal(SearchTab.Types, q.TabOverride);
            Assert.Equal("Actor", q.Pattern);
            Assert.True(SearchQuery.Parse("/").IsPrefixCommandListing);
            Assert.True(SearchQuery.Parse("/ty").IsPrefixCommandListing);
        }

        [Fact]
        public void PartialExtensionIsFile() => Assert.True(SearchQuery.Parse("MyActor.cp").LooksLikeFile);
        // ---------------------------------------------------------------- pasted code (QueryNormalizer)

        [Fact]
        public void UnfinishedCallKeepsTheNameAndTheParameterType()
        {
            var q = SearchQuery.Parse("AddMissingCategory(ESPLEInstanceFilte");
            Assert.Equal("AddMissingCategory", q.Pattern);
            Assert.Null(q.Container);
            Assert.Equal(new[] { "ESPLEInstanceFilte" }, q.ParameterHints);
            Assert.True(q.CallLike);
            Assert.Equal("code", q.Shape);
        }

        [Theory]
        [InlineData("Foo()", "Foo", null)]
        [InlineData("Foo(", "Foo", null)]
        [InlineData("UFoo::Bar(int32 A, const FString& B) const", "Bar", "UFoo")]
        [InlineData("void UFoo::Bar(int32 A);", "Bar", "UFoo")]
        [InlineData("virtual void Bar() override;", "Bar", null)]
        [InlineData("Obj->Func(Arg)", "Func", null)]
        [InlineData("this->Func(", "Func", null)]
        [InlineData("GetWorld()->SpawnActor<AFoo>(Class, ", "SpawnActor", null)]
        [InlineData("&UFoo::Bar", "Bar", "UFoo")]
        [InlineData("UFoo::Bar,", "Bar", "UFoo")]
        [InlineData("(UFoo::Bar)", "Bar", "UFoo")]
        [InlineData("void UFoo::Bar", "Bar", "UFoo")]
        [InlineData("TArray<FName>", "TArray", null)]
        [InlineData("TSubclassOf<AActor> ", "TSubclassOf", null)]
        [InlineData("class MYGAME_API UFoo : public UObject", "UFoo", null)]
        [InlineData("struct FBar {", "FBar", null)]
        [InlineData("UE::Math::TVector<double>::Dot(", "Dot", "UE::Math::TVector")]
        public void PastedCode(string text, string pattern, string container)
        {
            var q = SearchQuery.Parse(text);
            Assert.Equal(pattern, q.Pattern);
            Assert.Equal(container, q.Container);
            Assert.False(q.LooksLikeFile);
        }

        [Fact]
        public void ParameterHintsAreTheTypeNames()
        {
            var q = SearchQuery.Parse("UFoo::Bar(int32 A, const TArray<FName>& Names, class AActor* Owner = nullptr) const");
            Assert.Equal(new[] { "int32", "TArray", "AActor" }, q.ParameterHints);
        }

        [Fact]
        public void DottedCallTriesTheNameFirstThenTheClass()
        {
            var q = SearchQuery.Parse("Obj.Func(");
            Assert.Equal("Func", q.Pattern);
            Assert.Null(q.Container);
            var alt = Assert.Single(q.Alternatives);
            Assert.Equal("Obj", alt.Container);
            Assert.Equal("Func", alt.Pattern);
        }

        [Fact]
        public void QualifiedNameFallsBackToTheBareName()
        {
            var q = SearchQuery.Parse("AMyActor::GetActorLocation");
            var alt = Assert.Single(q.Alternatives);
            Assert.Null(alt.Container);
            Assert.Equal("GetActorLocation", alt.Pattern);
        }

        [Fact]
        public void TemplateArgumentIsTheAlternative()
        {
            var q = SearchQuery.Parse("TArray<FName>");
            Assert.Equal("FName", Assert.Single(q.Alternatives).Pattern);
        }

        [Theory]
        [InlineData("play cam")]
        [InlineData("A*Tick")]
        [InlineData("*Component")]
        [InlineData("static mesh")]
        [InlineData("class Foo")]
        [InlineData("operator()")]
        public void TypedNamesStayAsTyped(string text)
        {
            var q = SearchQuery.Parse(text);
            Assert.Equal(text, q.Pattern);
            Assert.Equal("plain", q.Shape);
            Assert.Empty(q.ParameterHints);
        }

        // ---------------------------------------------------------------- files, lines, paths

        [Theory]
        [InlineData("Foo.cpp(120,8)", "Foo.cpp", 120, 8)]
        [InlineData("Foo.cpp(120)", "Foo.cpp", 120, null)]
        [InlineData("Foo.cpp(120,8): error C2065: 'x': undeclared identifier", "Foo.cpp", 120, 8)]
        [InlineData("Foo.cpp:12:3: error: use of undeclared identifier 'x'", "Foo.cpp", 12, 3)]
        [InlineData("Foo.cpp#L120", "Foo.cpp", 120, null)]
        [InlineData("Foo.cpp line 120", "Foo.cpp", 120, null)]
        [InlineData("Foo.h, line 7", "Foo.h", 7, null)]
        public void FileWithLineInOtherFormats(string text, string file, int line, int? column)
        {
            var q = SearchQuery.Parse(text);
            Assert.Equal(file, q.Pattern);
            Assert.True(q.LooksLikeFile);
            Assert.Equal(line, q.Line);
            Assert.Equal(column, q.Column);
            Assert.Equal("location", q.Shape);
        }

        [Fact]
        public void CallWithANumberIsNotAFile()
        {
            var q = SearchQuery.Parse("Obj.Func(3)");
            Assert.Equal("Func", q.Pattern);
            Assert.False(q.LooksLikeFile);
            Assert.Null(q.Line);
        }

        [Theory]
        [InlineData(@"D:\Proj\Source\Foo.cpp", null)]
        [InlineData("D:/Proj/Source/Foo.cpp:12", 12)]
        [InlineData(@"D:\Proj\Source\Foo.cpp(12,3): error C2065: x", 12)]
        public void AbsolutePath(string text, int? line)
        {
            var q = SearchQuery.Parse(text);
            Assert.Equal(@"D:\Proj\Source\Foo.cpp", q.AbsolutePath);
            Assert.Equal("Foo.cpp", q.Pattern);
            Assert.Empty(q.PathFragments);
            Assert.True(q.LooksLikeFile);
            Assert.Equal(line, q.Line);
        }

        [Fact]
        public void IncludeLine()
        {
            var q = SearchQuery.Parse("#include \"Components/ActorComponent.h\"");
            Assert.Equal("ActorComponent.h", q.Pattern);
            Assert.Equal(new[] { "Components" }, q.PathFragments);
            Assert.True(q.LooksLikeFile);
            Assert.True(SearchQuery.Parse("#include <vector>").LooksLikeFile);
        }

        [Fact]
        public void UeEnsureOutput()
        {
            var q = SearchQuery.Parse(@"Ensure condition failed: Foo [File:D:\P\Source\Foo.cpp] [Line: 123]");
            Assert.Equal("Foo.cpp", q.Pattern);
            Assert.Equal(123, q.Line);
            Assert.NotNull(q.AbsolutePath);
        }

        [Fact]
        public void CrashStackFramePrefersTheFileAndKeepsTheFunction()
        {
            var q = SearchQuery.Parse(@"UnrealEditor-MyGame.dll!UFoo::Bar(int) [D:\P\Source\Foo.cpp:123]");
            Assert.Equal("Foo.cpp", q.Pattern);
            Assert.Equal(123, q.Line);
            Assert.Equal("stackFrame", q.Shape);
            var alt = Assert.Single(q.Alternatives);
            Assert.Equal("UFoo", alt.Container);
            Assert.Equal("Bar", alt.Pattern);
        }

        [Fact]
        public void VsCallStackFrameIsTheFunction()
        {
            var q = SearchQuery.Parse("UnrealEditor-MyGame.dll!UFoo::Bar(int a) Line 123\tC++");
            Assert.Equal("UFoo", q.Container);
            Assert.Equal("Bar", q.Pattern);
            Assert.Null(q.Line);
            Assert.Equal(new[] { "int" }, q.ParameterHints);
        }

        [Theory]
        [InlineData("/Game/UI/WBP_Main.WBP_Main_C", "WBP_Main", "/Game/UI/WBP_Main")]
        [InlineData("/Game/UI/WBP_Main", "WBP_Main", "/Game/UI/WBP_Main")]
        [InlineData("Blueprint'/Game/UI/WBP_Main.WBP_Main'", "WBP_Main", "/Game/UI/WBP_Main")]
        [InlineData("/Script/MyGame.MyClass", "MyClass", null)]
        public void AssetPaths(string text, string pattern, string assetPath)
        {
            var q = SearchQuery.Parse(text);
            Assert.False(q.IsPrefixCommandListing);
            Assert.Equal(pattern, q.Pattern);
            Assert.Equal(assetPath, q.AssetPath);
            Assert.False(q.LooksLikeFile);
        }

        [Fact]
        public void LineOfTheCurrentFile()
        {
            var q = SearchQuery.Parse(":120");
            Assert.True(q.CurrentFileLine);
            Assert.Equal(120, q.Line);
            Assert.True(q.IsEmpty);
            Assert.Equal(8, SearchQuery.Parse(":120:8").Column);
        }

        [Fact]
        public void QuotesMeanExact()
        {
            var q = SearchQuery.Parse("\"Collection\"");
            Assert.True(q.IsExact);
            Assert.Equal("Collection", q.Pattern);
        }
    }
}
