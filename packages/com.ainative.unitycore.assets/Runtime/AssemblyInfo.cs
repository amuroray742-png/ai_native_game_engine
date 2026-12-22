using System.Runtime.CompilerServices;
[assembly: InternalsVisibleTo("AiNative.UnityCore.Assets.Editor")]
[assembly: InternalsVisibleTo("AiNative.UnityCore.Assets.EditTests")]
[assembly: InternalsVisibleTo("AiNative.UnityCore.Assets.PlayTests")]
[assembly: InternalsVisibleTo("AiNative.UnityCore.UI.PlayTests")]
// 独立的 Player 验收程序集，只有显式启用时才参与验收。
#if AINATIVE_ACCEPTANCE
[assembly: InternalsVisibleTo("UIDemo.Acceptance")]
#endif
