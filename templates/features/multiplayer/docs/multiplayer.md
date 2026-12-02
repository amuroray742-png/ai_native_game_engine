# 接入自己的联机游戏

安装后原计分场景仍可单机试玩。Unity 的游戏程序集现在可以使用 UnityCore Network、UniTask、公开 Protobuf v2 协议和 Google.Protobuf。第一次打开 Unity 时，Package Manager 从 OpenUPM 解析 UniTask。

1. 在游戏场景的应用启动入口注册 `NetworkModule.TcpOnly()`，通过 `IMessageClient` 建立连接。在项目里定义玩法消息，使用 `MultiplayerCodec` 编解码公开信封中的命令和观察。参考框架子模块的 `packages/com.ainative.unitycore.network/README.md`。
2. 在游戏根目录执行 `dotnet build Server`。在自己的 `Server/` 里实现 `IGameWorkerService`，将工厂传给 `RoleHost` 的 `createWorker` 参数。Worker 负责装配本游戏规则、管理房间和推进 Tick；Auth、Lobby、Gateway 使用框架服务。可参照 `Framework/examples/server/GridGame/` 中的装配入口。现有公开协议支持最多八个席位。
3. 本地配置模板是 `Server/deployment.local.json`。按需要修改端口，从对应服务的 TLS 证书导出 DER 编码的公开证书到 `artifacts/certs/<serviceId>.cer`。模板默认需要 auth、lobby、worker、gateway 四个证书。私钥由各服务持有。
4. 运行以下命令输出已校验的部署清单。Runner 通过本游戏注册的模块读取场景，输出游戏 ID、版本和规范化后的配置摘要。Server 填入实际证书指纹并校验结果。实现房间逻辑后再启动游戏服务。

```sh
dotnet build Server
dotnet build Runner
dotnet Runner/bin/Debug/net10.0/Runner.dll describe --scenario Unity/Assets/StreamingAssets/game.scenario.json | dotnet Server/bin/Debug/net10.0/Server.dll Server/deployment.local.json artifacts/certs
```

提交 `Server/`、Unity 包与程序集配置和 `game.json`。重新克隆后运行 `python Framework/scripts/game.py prepare`，再打开 Unity。
