using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AiNative.Save.Storage;
using AiNative.Save.Tools;
using GameClient;
using SaveAcceptance;
using Xunit;

namespace AiNative.Save.Tests
{
    public class PackageTests
    {
        [Fact]
        public void GeneratedSourceMatchesTheCompiledPlayerFixture()
        {
            var code = SaveCode.Generate<SaveSample>();
            Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "expected.txt")).ReplaceLineEndings("\n"), code.Source);
            Assert.Contains("\"FormerName\":\"points\"", code.Description);
            Assert.DoesNotContain("Transient", code.Description);
            var generated = SaveSampleCodec.Create(_ => true);
            var bytes = generated.Encode(new SaveSample { Score = 7, Transient = 8 });
            Assert.Equal("{\"score\":7}", Encoding.UTF8.GetString(bytes.CopyBytes()));
            Assert.Equal(7, generated.Decode(bytes).Score);
            Assert.Throws<ArgumentException>(() => generated.Encode(new SaveSample { Score = -1 }));
        }

        [Fact]
        public async Task OlderImportCannotReplaceANewerTarget()
        {
            var store = new MemorySaveStore();
            var old = new SaveRegistry(ScoreProgress.Score);
            var source = (await ProfileSession.CreateProfileAsync(store, old, "source")).Session!;
            var target = (await ProfileSession.CreateProfileAsync(store, ScoreProgress.Registry, "target")).Session!;
            var a = new SavePoint("story", "a");
            Assert.True((await source.CommitAsync(source.Begin(a).Set(ScoreProgress.Score, 1))).Succeeded);
            Assert.True((await target.CommitAsync(ScoreProgress.Capture(target, a, 99))).Succeeded);
            byte[] pack = SavePackage.Export(source.Image, "basic");
            Assert.Throws<InvalidDataException>(() => SavePackage.Preview(pack, "basic", store, "target", old, _ => true));
            Assert.Equal(target.Image.CommitId, store.Read("target").CommitId);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("story", null)]
        [InlineData("story", "a")]
        public async Task ScopedImportProtectsExistingProfileAndRejectsStalePreview(string? slot, string? point)
        {
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            try
            {
                var store = new FileSaveStore(directory);
                var modules = ScoreProgress.Registry;
                var source = (await ProfileSession.CreateProfileAsync(store, modules, "source")).Session!;
                var target = (await ProfileSession.CreateProfileAsync(store, modules, "target")).Session!;
                var a = new SavePoint("story", "a");
                var b = new SavePoint("story", "b");
                Assert.True((await source.CommitAsync(ScoreProgress.Capture(source, a, 7))).Succeeded);
                Assert.True((await target.CommitAsync(ScoreProgress.Capture(target, a, 30))).Succeeded);
                Assert.True((await target.CommitAsync(ScoreProgress.Capture(target, b, 10))).Succeeded);
                string diagnostic = SavePackage.Diagnostics(target.Image);
                Assert.DoesNotContain("target", diagnostic);
                Assert.DoesNotContain("story", diagnostic);
                byte[] pack = SavePackage.Export(source.Image, "basic", slot, point);
                ImportPreview Preview() => SavePackage.Preview(pack, "basic", store, "target", modules, _ => true);
                Assert.Throws<InvalidDataException>(() => SavePackage.Preview(pack, "other", store, "target", modules, _ => true));
                Assert.Throws<InvalidDataException>(() => SavePackage.Preview(pack, "basic", store, "target", modules, _ => false));
                var old = Preview();
                Assert.Equal(SaveStatus.Conflict, old.Apply().Status);
                Assert.Equal(target.Image.CommitId, store.Read("target").CommitId);
                var updated = Preview().Apply(true);
                Assert.True(updated.Succeeded);
                Assert.Equal(SaveStatus.Conflict, old.Apply(true).Status);
                Assert.Contains(store.InspectRecovery("target"), x => x.Independent && x.Image.CommitId == target.Image.CommitId);
                var opened = (await ProfileSession.OpenProfileAsync(store, modules, "target")).Session!;
                Assert.Equal(7, opened.Read(a, ScoreProgress.Score));
                Assert.Equal(slot == null ? 7 : 30, opened.Read(a, ScoreProgress.Best));
                Assert.Equal(point == null ? 1 : 2, opened.ListPoints().Count);
                if (slot != null && point == null)
                { Assert.Null(opened.ContinuePoint); }
                if (slot == null)
                {
                    Assert.True(SavePackage.Preview(pack, "basic", store, "new", modules, _ => true).Apply().Succeeded);
                }
                using var envelope = JsonDocument.Parse(pack);
                Guid baseline = store.Read("target").CommitId;
                byte[] body = envelope.RootElement.GetProperty("body").GetBytesFromBase64();
                pack = JsonSerializer.SerializeToUtf8Bytes(new { digest = "changed", body });
                Assert.Equal("Checksum", Assert.Throws<InvalidDataException>(() => Preview()).Message);
                Assert.Equal(baseline, store.Read("target").CommitId);
                foreach (string invalid in new[] { "{", "{\"digest\":\"\\a\"}", "{}", "{\"body\":\"!\"}", "[]" })
                {
                    pack = Encoding.UTF8.GetBytes(invalid);
                    Assert.Throws<InvalidDataException>(() => Preview());
                    Assert.Equal(baseline, store.Read("target").CommitId);
                }
            }
            finally { if (Directory.Exists(directory)) { Directory.Delete(directory, true); } }
        }
    }
}
