using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AiNative.UnityCore.EditTests")]
[assembly: InternalsVisibleTo("AiNative.UnityCore.PlayTests")]
// 其他包的测试只通过测试程序集模拟进入和退出 Play。
[assembly: InternalsVisibleTo("AiNative.UnityCore.TestSupport")]
