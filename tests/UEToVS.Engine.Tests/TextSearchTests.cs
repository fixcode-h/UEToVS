using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UEToVS.Contracts;
using UEToVS.Engine.Rpc;
using Xunit;

namespace UEToVS.Engine.Tests
{
    /// <summary>v0.13.0 full-text search behind the RPC: built after the symbol index, follows changes, honours the switch.</summary>
    public sealed class TextSearchTests
    {
        private static EngineHost Start(FakeUnrealTree tree, params string[] extra)
        {
            var args = new List<string> { "--status", "--solution-dir", tree.ProjectRoot, "--project", tree.ProjectFile, "--no-watch" };
            args.AddRange(extra);
            var options = EngineOptions.Parse(args.ToArray(), out var error);
            Assert.Null(error);
            return new EngineHost(options);
        }

        private static async Task ReadyAsync(EngineHost host)
        {
            _ = host.StartIndexing();
            Assert.True(await host.Index.WaitForReadyAsync(CancellationToken.None));
            await SettledAsync(host);
        }

        private static async Task SettledAsync(EngineHost host)
        {
            for (int i = 0; i < 200; i++)
            {
                await host.TextSearch.SyncTask;
                if (host.TextSearch.Status().State == TextIndexState.Ready && host.TextSearch.SyncTask.IsCompleted) return;
                await Task.Delay(25);
            }
            Assert.Fail("the full-text index did not become ready");
        }

        private static Task<TextSearchResponse> Find(EngineService s, string text, bool nonProject = false, bool matchCase = false, bool wholeWord = false) =>
            s.SearchTextAsync(new TextSearchRequest { Text = text, IncludeNonProject = nonProject, MatchCase = matchCase, WholeWord = wholeWord }, CancellationToken.None);

        [Fact]
        public async Task FindsLinesInProjectAndEngine_AndFollowsChanges()
        {
            using var tree = new FakeUnrealTree();
            using var host = Start(tree);
            await ReadyAsync(host);
            var service = new EngineService(host, 1);

            // a call site and a comment: neither is a declaration, so the symbol search never listed them
            var r = await Find(service, "AMyCharacter::Fire(float");
            Assert.Equal(TextIndexState.Ready, r.State);
            var hit = Assert.Single(r.Hits);
            Assert.EndsWith("MyCharacter.cpp", hit.FilePath);
            Assert.Equal(1, hit.Line);
            Assert.Equal("void AMyCharacter::Fire(float Power) {}", hit.Preview);
            Assert.Equal(5, hit.PreviewColumn);

            // engine files are only counted until they are asked for
            r = await Find(service, "class CORE_API FString");
            Assert.Empty(r.Hits);
            Assert.True(r.NonProjectCandidates > 0);
            r = await Find(service, "class CORE_API FString", nonProject: true);
            Assert.EndsWith("UnrealString.h", Assert.Single(r.Hits).FilePath);
            // other kinds of listed files: config, Build.cs
            Assert.Contains((await Find(service, "[/Script/Engine.Engine]")).Hits, h => h.FilePath.EndsWith("DefaultEngine.ini"));
            Assert.Contains((await Find(service, "ModuleRules")).Hits, h => h.FilePath.EndsWith("MyGame.Build.cs"));

            Assert.Empty((await Find(service, "amycharacter::fire", matchCase: true)).Hits);
            Assert.NotEmpty((await Find(service, "amycharacter::fire")).Hits);
            Assert.Empty((await Find(service, "MyCharacte", wholeWord: true)).Hits);
            Assert.True((await Find(service, "x")).TooShort);

            // saved with new text: found at once (scanned as pending), the old text is gone
            string cpp = tree.P("Game/Source/MyGame/Private/MyCharacter.cpp");
            File.WriteAllText(cpp, "#include \"MyCharacter.h\"\nvoid AMyCharacter::Fire(float Power) { LaunchRocket(Power); }\n");
            File.SetLastWriteTimeUtc(cpp, DateTime.UtcNow.AddSeconds(5));
            host.Changes.Enqueue(new[] { new FileChange { FilePath = cpp, Kind = FileChangeKind.Changed } }, "test");
            await host.Changes.FlushAsync();
            Assert.EndsWith("MyCharacter.cpp", Assert.Single((await Find(service, "LaunchRocket(Power)")).Hits).FilePath);
            Assert.Empty((await Find(service, "Fire(float Power) {}")).Hits);

            // unsaved editor text wins over the disk
            await service.UpdateUnsavedBufferAsync(new UnsavedBufferUpdate { FilePath = cpp, Text = "void AMyCharacter::Fire(float Power) { OnlyInTheEditor(); }\n" }, CancellationToken.None);
            Assert.Single((await Find(service, "OnlyInTheEditor")).Hits);
            Assert.Empty((await Find(service, "LaunchRocket")).Hits);
            await service.UpdateUnsavedBufferAsync(new UnsavedBufferUpdate { FilePath = cpp, Text = null }, CancellationToken.None);

            // deleted
            string widget = tree.P("Game/Plugins/Tools/MyTools/Source/MyToolsEditor/Public/ToolWidget.h");
            Assert.Single((await Find(service, "SToolWidget")).Hits);
            File.Delete(widget);
            host.Changes.Enqueue(new[] { new FileChange { FilePath = widget, Kind = FileChangeKind.Deleted } }, "test");
            await host.Changes.FlushAsync();
            Assert.Empty((await Find(service, "SToolWidget")).Hits);

            // a rebuild puts the pending file into a shard
            host.RebuildIndex(RebuildScope.Text);
            await SettledAsync(host);
            var status = await service.GetTextIndexStatusAsync(CancellationToken.None);
            Assert.Equal(0, status.Pending);
            Assert.True(status.Files > 5 && status.DiskBytes > 0);
            Assert.Single((await Find(service, "LaunchRocket(Power)")).Hits);
        }

        [Fact]
        public async Task SurvivesRestart_AndTheSwitchDeletesIt()
        {
            using var tree = new FakeUnrealTree();
            string folder;
            using (var host = Start(tree, "--skip-engine"))
            {
                await ReadyAsync(host);
                folder = Path.Combine(host.Paths.Root, Search.TextSearchService.FolderName);
                Assert.NotEmpty(Directory.GetFiles(folder, "*.utx"));
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }
            var before = Directory.GetFiles(folder, "*.utx").Select(f => new FileInfo(f).LastWriteTimeUtc).ToArray();
            using (var host = Start(tree, "--skip-engine"))
            {
                await ReadyAsync(host);
                var service = new EngineService(host, 1);
                Assert.Single((await Find(service, "AMyCharacter::Fire")).Hits);
                // nothing changed: no shard was written again
                Assert.Equal(before, Directory.GetFiles(folder, "*.utx").Select(f => new FileInfo(f).LastWriteTimeUtc).ToArray());

                host.ApplyIndexingSettings(new IndexingSettings { TextIndexEnabled = false });
                var off = await Find(service, "AMyCharacter::Fire");
                Assert.Equal(TextIndexState.Disabled, off.State);
                Assert.Empty(off.Hits);
                Assert.False(Directory.Exists(folder));

                host.ApplyIndexingSettings(new IndexingSettings { TextIndexEnabled = true });
                await SettledAsync(host);
                Assert.Single((await Find(service, "AMyCharacter::Fire")).Hits);
            }
        }
    }
}
