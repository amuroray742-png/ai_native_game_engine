#:property PublishAot=false
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;

// 只读取程序集清单。不要把待验插件载入工具进程。
var identities = new Dictionary<string, string?>();
foreach (string path in JsonSerializer.Deserialize<string[]>(Console.In.ReadToEnd())!)
{
    try
    {
        identities.Add(path, AssemblyName.GetAssemblyName(path).FullName);
    }
    catch (BadImageFormatException)
    {
        // 原生 DLL 没有 CLR 程序集名称，由部署清单按目标平台单独核验。
        identities.Add(path, null);
    }
}
Console.WriteLine(JsonSerializer.Serialize(identities));
