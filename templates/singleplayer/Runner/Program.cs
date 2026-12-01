using System;
using AiNative.Headless;
using AiNative.Hosting;
using ClickGame;

return new CliRunner(new GameRegistry(new ScoreModule())).Run(args, Console.Out, Console.Error);
