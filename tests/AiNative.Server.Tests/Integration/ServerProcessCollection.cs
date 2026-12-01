using Xunit;

namespace AiNative.Server.Tests.Integration;

// 多进程夹具使用真实的握手、心跳和恢复期限，避免多个服务集群同时争用 CI 主机。
[CollectionDefinition(nameof(ServerProcessCollection), DisableParallelization = true)]
public sealed class ServerProcessCollection { }
