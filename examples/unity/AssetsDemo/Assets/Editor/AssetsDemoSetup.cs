using System;
using System.IO;
using AiNative.UnityCore.Assets.Editor;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class AssetsDemoSetup
{
    public static void ReloadOn() { SetReload(false); }
    public static void ReloadOff() { SetReload(true); }
    private static void SetReload(bool disabled)
    {
        EditorSettings.enterPlayModeOptionsEnabled = true;
        EditorSettings.enterPlayModeOptions = disabled ? EnterPlayModeOptions.DisableDomainReload : EnterPlayModeOptions.None;
        AssetDatabase.SaveAssets();
    }
    public static void Create()
    {
        ConfigureBuildSettings();
        DemoControlsSetup.CreateMissingControls();
        const string root = "Assets/Probe";
        var settings = AssetDatabase.LoadAssetAtPath<AssetGroups>("Assets/ResourceGroups.asset");
        if (settings == null)
        {
            settings = ScriptableObject.CreateInstance<AssetGroups>();
            AssetDatabase.CreateAsset(settings, "Assets/ResourceGroups.asset");
        }
        if (AssetDatabase.LoadAssetAtPath<DemoData>(root + "/Data.asset") == null) { AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<DemoData>(), root + "/Data.asset"); }
        if (!File.Exists(root + "/Tone.wav"))
        {
            using var writer = new BinaryWriter(File.Create(root + "/Tone.wav"));
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + 1600);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
            writer.Write((short)1); writer.Write((short)1); writer.Write(8000); writer.Write(16000);
            writer.Write((short)2); writer.Write((short)16); writer.Write(System.Text.Encoding.ASCII.GetBytes("data")); writer.Write(1600);
            for (int i = 0; i < 800; i++) { writer.Write((short)(Math.Sin(i * Math.PI * 440 / 4000) * 1000)); }
        }
        AssetDatabase.ImportAsset(root + "/Tone.wav");
        if (AssetDatabase.LoadAssetAtPath<Texture2D>(root + "/SpriteSet.asset") == null)
        {
            var texture = new Texture2D(2, 2) { name = "sprite-texture" };
            texture.SetPixels(new[] { Color.red, Color.green, Color.blue, Color.white }); texture.Apply();
            AssetDatabase.CreateAsset(texture, root + "/SpriteSet.asset");
            var sprite = Sprite.Create(texture, new Rect(0, 0, 2, 2), Vector2.zero); sprite.name = "icon";
            AssetDatabase.AddObjectToAsset(sprite, texture);
        }
        var content = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        SceneManager.MoveGameObjectToScene(cube, content);
        cube.GetComponent<Renderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(root + "/SharedMaterial.mat");
        EditorSceneManager.SaveScene(content, root + "/Content.unity");
        EditorSceneManager.CloseScene(content, true);
        ResourceGroup Group(string id, string path) => new ResourceGroup { Id = id, Assets = new[] { new ResourceAddress { Asset = AssetDatabase.LoadMainAssetAtPath(path) } } };
        settings.AddressMode = ResourceAddressMode.FullPath;
        settings.Groups = new[] { Group("A", root + "/A.prefab"), Group("B", root + "/B.prefab"), Group("Data", root + "/Data.asset"),
            Group("Scene", root + "/Content.unity"), Group("Audio", root + "/Tone.wav"), Group("Sprites", root + "/SpriteSet.asset"),
            DemoControlsSetup.Group(DemoControlsSetup.AssetsPanel) };
        EditorUtility.SetDirty(settings);
        var bootstrap = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        var host = new GameObject("Assets Demo");
        SceneManager.MoveGameObjectToScene(host, bootstrap);
        DemoControlsSetup.AddStatus(host.AddComponent<AssetsDemoBootstrap>());
        var camera = new GameObject("Camera");
        SceneManager.MoveGameObjectToScene(camera, bootstrap);
        camera.AddComponent<Camera>();
        camera.transform.position = new Vector3(0, 0, -6);
        EditorSceneManager.SaveScene(bootstrap, "Assets/Bootstrap.unity");
        EditorSceneManager.CloseScene(bootstrap, true);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene("Assets/Bootstrap.unity", true) };
        PlayerSettings.runInBackground = true;
        AssetDatabase.SaveAssets();
    }
    public static void BuildContent() => BuildContent(null);
    public static void ConfigureBuildSettings()
    {
        // 与 ExampleUrpSetup 一致，保留全部网格通道以绕过
        // Unity 6000.3.23f1 的原生着色器顶点通道分析泄漏。
        PlayerSettings.stripUnusedMeshComponents = false;
        AssetDatabase.SaveAssets();
    }
    public static void BuildContentBuiltin() => BuildContent(AssetBuildBackend.Builtin);
    public static void BuildContentSbp() => BuildContent(AssetBuildBackend.ScriptableBuildPipeline);
    private static void BuildContent(AssetBuildBackend? backend)
    {
        string output = Path.GetFullPath("BuildArtifacts/DemoContent/" + Guid.NewGuid().ToString("N"));
        var settings = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<AssetGroups>("Assets/ResourceGroups.asset"));
        try
        {
            if (backend.HasValue) { settings.BuildBackend = backend.Value; }
            ShaderProbeSetup.Include(settings);
            AssetBuilder.Build(settings, output, new AssetBuildOptions { Target = EditorUserBuildSettings.activeBuildTarget });
            AssetDeployment.CopyLatestToStreamingAssets(settings);
        }
        finally { UnityEngine.Object.DestroyImmediate(settings); }
        AssetDatabase.Refresh();
    }
    public static void BuildMono() { BuildPlayer(ScriptingImplementation.Mono2x, "Mono"); }
    public static void BuildMonoStandard() { BuildPlayer(ScriptingImplementation.Mono2x, "Mono", true); }
    public static void BuildIl2CppStandard() { BuildPlayer(ScriptingImplementation.IL2CPP, "Il2Cpp", true); }
    public static void BuildIl2Cpp() { BuildPlayer(ScriptingImplementation.IL2CPP, "Il2Cpp"); }
    private static void BuildPlayer(ScriptingImplementation backend, string name, bool standard = false)
    {
        var target = UnityEditor.Build.NamedBuildTarget.Standalone;
        var previous = PlayerSettings.GetScriptingBackend(target);
        bool previousStrict = PlayerSettings.strictShaderVariantMatching;
        bool previousDefaultApis = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64);
        var previousApis = PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64);
        try
        {
            PlayerSettings.SetScriptingBackend(target, backend);
            PlayerSettings.strictShaderVariantMatching = true;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 });
            string output = Path.GetFullPath("../../../TestResults/assets-players/" + name + "/AssetsDemo.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            var options = new BuildPlayerOptions
            {
                scenes = new[] { "Assets/Bootstrap.unity" }, locationPathName = output,
                extraScriptingDefines = new[] { "AINATIVE_ACCEPTANCE" },
                target = BuildTarget.StandaloneWindows64,
                options = backend == ScriptingImplementation.Mono2x ? BuildOptions.Development : BuildOptions.None
            };
            var report = standard ? BuildPipeline.BuildPlayer(options) : AssetPlayerBuildSupport.BuildDeployedPlayer(options);
            if (report.summary.result != BuildResult.Succeeded) { throw new Exception("Player build failed: " + report.summary.result); }
        }
        finally
        {
            PlayerSettings.SetScriptingBackend(target, previous);
            PlayerSettings.strictShaderVariantMatching = previousStrict;
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, previousApis);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, previousDefaultApis);
        }
    }
}
