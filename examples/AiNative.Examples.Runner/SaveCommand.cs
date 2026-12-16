using System;
using System.IO;
using AiNative.Hosting;
using AiNative.Save;
using AiNative.Save.Storage;
using AiNative.Save.Tools;
using ClickGame;
using GameClient;

namespace AiNative.Examples.Runner
{
    internal static class SaveCommand
    {
        internal static int Run(string[] args)
        {
            if (args.Length != 2)
            {
                Console.Error.WriteLine("Usage: save <test-id> < requests.jsonl");
                return 2;
            }
            string root = Path.Combine("TestResults", "save-tools", SaveId.Check(args[1]));
            var commands = new SaveConsole(new FileSaveStore(root), new ScoreRecipe(), Start);
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                Console.WriteLine(commands.ExecuteAsync(line).GetAwaiter().GetResult());
            }
            return 0;
        }

        private static object Start(LoadCandidate candidate)
        {
            var configuration = JsonData.Write(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("initialScore", candidate.Get(ScoreProgress.Score));
                w.WriteEndObject();
            });
            using var game = new ScoreModule().Create(configuration, 0);
            return game.Observe().Clone();
        }
    }
}
