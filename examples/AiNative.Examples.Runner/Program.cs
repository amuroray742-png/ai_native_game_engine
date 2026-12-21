using System;
using AiNative.GridGame.Hosting;
using AiNative.Headless;
using AiNative.Hosting;
using AiNative.Physics.Jolt;
using AiNative.PhysicsSandbox.Hosting;

namespace AiNative.Examples.Runner
{
    public static class ExampleGames
    {
        // 入口显式装配游戏模块。创建模块注册表时不会初始化 Jolt。
        public static GameRegistry CreateRegistry()
        {
            NativeBridgeLoader.Configure();
            return new GameRegistry(new GridGameModule(), new ArenaModule(new JoltWorldFactory(), "ainative_jolt"));
        }
    }

    internal static class Program
    {
        private static int Main(string[] args) =>
            args.Length > 0 && args[0] == "save-history" ? SaveHistory.Run(args).GetAwaiter().GetResult() :
            args.Length > 0 && args[0] == "save-batch" ? SaveRegression.Run(args) :
            args.Length > 0 && args[0] == "save" ? SaveCommand.Run(args) : new CliRunner(ExampleGames.CreateRegistry()).Run(args, Console.Out, Console.Error);
    }
}
