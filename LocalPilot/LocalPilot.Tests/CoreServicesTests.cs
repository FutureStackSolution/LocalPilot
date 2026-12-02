using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalPilot.Editor;
using LocalPilot.Services;
using LocalPilot.Settings;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LocalPilot.Tests
{
    [TestClass]
    public class CoreServicesTests
    {
        [TestMethod]
        public void CodeSkeletonizer_PreservesLineNumbersAndSignatures()
        {
            string source = string.Join("\n", new[]
            {
                "namespace Demo {",
                "    public class Calculator {",
                "        public int Add(int a, int b) {",
                "            return a + b;",
                "        }",
                "    }",
                "}"
            });

            string skeleton = CodeSkeletonizer.SkeletonizeWithLineNumbers(source, "Calculator", 3);
            Assert.IsFalse(string.IsNullOrWhiteSpace(skeleton));
            Assert.IsTrue(skeleton.Contains("Calculator"));
            Assert.IsTrue(skeleton.Contains("Add"));
        }

        [TestMethod]
        public void InlineDiffService_ComputesHunksAndFindsNearest()
        {
            string testFile = Path.Combine(Path.GetTempPath(), $"lp_diff_test_{Guid.NewGuid():N}.cs");
            string before = "line1\nline2\nline3\n";
            string after = "line1\nline2_modified\nline3\nline4_added\n";

            InlineDiffService.Instance.SetFileDiff(testFile, before, after);
            var hunks = InlineDiffService.Instance.GetHunks(testFile);

            Assert.IsTrue(hunks.Count >= 1);
            var nearest = InlineDiffService.Instance.FindHunkAtOrNearestLine(testFile, 1);
            Assert.IsNotNull(nearest);

            // Clear diff
            InlineDiffService.Instance.SetFileDiff(testFile, after, after);
            Assert.AreEqual(0, InlineDiffService.Instance.GetHunks(testFile).Count);
        }

        [TestMethod]
        public void ChatMentionService_FiltersSlashCommands()
        {
            var all = ChatMentionService.GetSlashSuggestions(string.Empty);
            Assert.IsTrue(all.Any(i => i.Label == "/team"));

            var filtered = ChatMentionService.GetSlashSuggestions("/te");
            Assert.IsTrue(filtered.Any(i => i.Label == "/team"));
            Assert.IsFalse(filtered.Any(i => i.Label == "/fix"));
        }

        [TestMethod]
        public void ExternalGraphService_LoadsAndQueriesNeighborhood()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"lp_graph_test_{Guid.NewGuid():N}");
            string graphDir = Path.Combine(tempRoot, "graphify-out");
            Directory.CreateDirectory(graphDir);

            try
            {
                string json = @"{
  ""nodes"": [
    { ""id"": ""AuthService"", ""label"": ""AuthService"", ""source_file"": ""Services/AuthService.cs"" },
    { ""id"": ""TokenValidator"", ""label"": ""TokenValidator"", ""source_file"": ""Services/TokenValidator.cs"" }
  ],
  ""links"": [
    { ""source"": ""AuthService"", ""target"": ""TokenValidator"", ""relation"": ""calls"" }
  ]
}";
                File.WriteAllText(Path.Combine(graphDir, "graph.json"), json);

                bool loaded = ExternalGraphService.Instance.TryLoadForSolution(tempRoot);
                Assert.IsTrue(loaded);

                string summary = ExternalGraphService.Instance.QueryNeighborhoodSummary("Update AuthService token checks");
                Assert.IsFalse(string.IsNullOrWhiteSpace(summary));
                Assert.IsTrue(summary.Contains("TokenValidator"));
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [TestMethod]
        public void InlineEditBar_StripCodeFences_HandlesProseAndVariants()
        {
            Assert.AreEqual("return a + b;", InlineEditBarManager.StripCodeFences("```csharp\nreturn a + b;\n```"));
            Assert.AreEqual("int x = 1;", InlineEditBarManager.StripCodeFences("Here is the fix:\n```c#\nint x = 1;```"));
            Assert.AreEqual("plain code", InlineEditBarManager.StripCodeFences("  plain code  "));
            Assert.AreEqual(string.Empty, InlineEditBarManager.StripCodeFences("   \r\n  "));
        }

        [TestMethod]
        public async Task NextEditPredictor_HandlesDuplicatesSameFileNamesAndRelativePaths()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"lp_next_test_{Guid.NewGuid():N}");
            string graphDir = Path.Combine(tempRoot, "graphify-out");
            string modelsDir = Path.Combine(tempRoot, "Models");
            string vmDir = Path.Combine(tempRoot, "ViewModels");
            Directory.CreateDirectory(graphDir);
            Directory.CreateDirectory(modelsDir);
            Directory.CreateDirectory(vmDir);

            string modelUser = Path.Combine(modelsDir, "User.cs");
            string vmUser = Path.Combine(vmDir, "User.cs");
            File.WriteAllText(modelUser, "public class UserModel { public string Name { get; set; } }");
            File.WriteAllText(vmUser, "public class UserViewModel { }");

            try
            {
                // Includes duplicate case-insensitive node ID ("UserModel" and "usermodel")
                // and same filename ("User.cs") in two different directories.
                string json = @"{
  ""nodes"": [
    { ""id"": ""UserModel"", ""label"": ""UserModel"", ""source_file"": ""Models/User.cs"", ""line"": 1 },
    { ""id"": ""usermodel"", ""label"": ""UserModelDup"", ""source_file"": ""Models/User.cs"", ""line"": 1 },
    { ""id"": ""UserViewModel"", ""label"": ""UserViewModel"", ""source_file"": ""ViewModels/User.cs"", ""line"": 12 },
    { ""id"": ""GhostNode"", ""label"": ""GhostNode"", ""source_file"": ""Missing/Ghost.cs"", ""line"": 5 }
  ],
  ""links"": [
    { ""source"": ""UserModel"", ""target"": ""GhostNode"", ""relation"": ""calls"" },
    { ""source"": ""UserModel"", ""target"": ""UserViewModel"", ""relation"": ""binds_to"" }
  ]
}";
                File.WriteAllText(Path.Combine(graphDir, "graph.json"), json);
                Assert.IsTrue(ExternalGraphService.Instance.TryLoadForSolution(tempRoot));

                var pred = await NextEditPredictor.Instance.PredictNextJumpAsync(
                    modelUser,
                    "public class UserModel { }",
                    "public class UserModel { public string Name { get; set; } }",
                    CancellationToken.None,
                    tempRoot);

                Assert.IsNotNull(pred);
                Assert.AreEqual(Path.GetFullPath(vmUser), Path.GetFullPath(pred.TargetFilePath));
                Assert.AreEqual(12, pred.TargetLine);
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [TestMethod]
        public async Task ChatMentionService_ResolvesMultipleMentionsInParallel()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"lp_mention_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            try
            {
                File.WriteAllText(Path.Combine(tempRoot, "Alpha.cs"), "public class Alpha { public void Run() {} }");
                File.WriteAllText(Path.Combine(tempRoot, "Beta.cs"), "public class Beta { public int Value => 42; }");

                string resolved = await ChatMentionService.ResolveMentionsAsync(
                    "Compare @Alpha.cs and @Beta.cs and @Alpha.cs",
                    tempRoot,
                    CancellationToken.None);

                Assert.IsFalse(string.IsNullOrWhiteSpace(resolved));
                Assert.IsTrue(resolved.Contains("PINNED FILE (@Alpha.cs)"));
                Assert.IsTrue(resolved.Contains("PINNED FILE (@Beta.cs)"));
                // Deduplicated: Alpha.cs should appear only once
                int firstIdx = resolved.IndexOf("PINNED FILE (@Alpha.cs)", StringComparison.Ordinal);
                int secondIdx = resolved.IndexOf("PINNED FILE (@Alpha.cs)", firstIdx + 1, StringComparison.Ordinal);
                Assert.AreEqual(-1, secondIdx);
            }
            finally
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }

        [TestMethod]
        public void MultiProvider_SupportsUpToFiveProvidersAndRoutesByQualifiedModel()
        {
            var settings = new LocalPilotSettings();
            for (int i = 1; i <= 6; i++)
            {
                settings.Providers.Add(new ProviderEndpointProfile
                {
                    Id = $"p{i}",
                    Name = $"Provider {i}",
                    ProviderType = i == 1 ? LlmProviderType.Ollama : LlmProviderType.OpenAiCompatible,
                    BaseUrl = $"http://localhost:{11430 + i}/v1",
                    Enabled = true
                });
            }

            var effective = settings.GetEffectiveProviders();
            Assert.AreEqual(5, effective.Count);

            var composite = new CompositeLlmService(effective);
            Assert.AreEqual(5, composite.Routes.Count);

            var route1 = composite.ResolveRoute("p1::qwen2.5-coder:7b");
            Assert.AreEqual("p1", route1.Profile.Id);
            Assert.AreEqual("qwen2.5-coder:7b", route1.RawModel);

            var route3 = composite.ResolveRoute("p3::deepseek-chat");
            Assert.AreEqual("p3", route3.Profile.Id);
            Assert.AreEqual("deepseek-chat", route3.RawModel);
        }
    }
}
