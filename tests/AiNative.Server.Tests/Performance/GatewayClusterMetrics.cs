using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace AiNative.Server.Tests.Integration;

internal sealed partial class GatewayProcessCluster
{
    internal async Task<Dictionary<string, JsonElement>> MeasureAsync(string command, string expectedEvent)
    {
        var roles = await Task.WhenAll(_children.Select(async child =>
        {
            await child.Process.StandardInput.WriteLineAsync(command);
            JsonElement result = await child.Metrics.Reader.ReadAsync(_deadline);
            Assert.Equal(expectedEvent, result.GetProperty("Event").GetString());
            return (child.Name, result);
        }));
        return roles.ToDictionary(role => role.Name, role => role.result);
    }
}
