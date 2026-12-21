using AiNative.UnityCore.Save.Editor;
using UnityEditor;

namespace GameClient
{
    [InitializeOnLoad]
    internal static class RegisterScoreTools
    {
        static RegisterScoreTools()
        {
            if (System.IO.File.Exists("Assets/Game/Hosting/ScoreModule.cs"))
            {
                PlayerSaveWindow.Register("game", new ScoreRecipe());
            }
        }
    }
}
