using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using AiNative.Core;
using AiNative.Hosting;
using AiNative.Unity;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed class ReplayPlayTests
{
    [UnityTest]
    public IEnumerator CompareTheConfiguredGameWithRunner()
    {
        string destination = Environment.GetEnvironmentVariable("AINATIVE_REPLAY_OUTPUT");
        if (string.IsNullOrEmpty(destination)) { yield break; }
        yield return SceneManager.LoadSceneAsync("Main");
        var module = UnityEngine.Object.FindFirstObjectByType<GameSessionView>().Module;
        var registry = new GameRegistry(module);
        var scene = registry.ReadScenario(Read("AINATIVE_SCENE"));
        var commands = CommandFile.Read(Read("AINATIVE_COMMANDS"), module);
        ulong seed = ulong.Parse(Environment.GetEnvironmentVariable("AINATIVE_SEED"));
        using var game = module.Create(scene.Configuration, seed);
        var files = module.CodeTypes.Select(t => t.Assembly.Location).Concat(new[]
        {
            typeof(ReplayPlayTests).Assembly.Location, typeof(GameSessionView).Assembly.Location,
            typeof(IGameModule).Assembly.Location, typeof(RuntimeState).Assembly.Location,
            typeof(JsonElement).Assembly.Location
        }).Distinct().OrderBy(path => path, StringComparer.Ordinal);
        var components = JsonData.Write(w =>
        {
            w.WriteStartObject();
            foreach (string file in files) { w.WriteString(Path.GetFileName(file), JsonData.Hash(File.ReadAllBytes(file))); }
            foreach (string native in module.NativeLibraries)
            {
                string name = Application.platform == RuntimePlatform.OSXEditor ? "lib" + native + ".dylib" :
                    Application.platform == RuntimePlatform.WindowsEditor ? native + ".dll" : "lib" + native + ".so";
                string file = Directory.GetFiles(Path.Combine(Application.dataPath, "Plugins"), name, SearchOption.AllDirectories).Single();
                w.WriteString(name, JsonData.Hash(File.ReadAllBytes(file)));
            }
            w.WriteEndObject();
        });
        var identity = new HostEnvironment("Unity " + Application.unityVersion, Application.platform.ToString(),
            RuntimeInformation.ProcessArchitecture.ToString(), components);
        var run = HostVerification.Record(module, scene.Configuration, game, commands, identity);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(run.Replay.GetRawText());
        output.Write(bytes, 0, bytes.Length);
        Assert.That(run.Replay.ValueKind, Is.EqualTo(JsonValueKind.Object));
    }

    private static JsonElement Read(string variable) =>
        JsonData.Parse(File.ReadAllBytes(Environment.GetEnvironmentVariable(variable)));
}
