#nullable enable
using Core = AiNative.UnityCore.Core;

namespace GameClient
{
    public static partial class GameApplication
    {
        static partial void ConfigureSave(Core core)
        {
            _attachSave = PlayerSaveMenu.Configure(core);
        }
    }
}
