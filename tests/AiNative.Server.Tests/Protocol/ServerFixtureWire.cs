using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiNative.GridGame.Multiplayer.Protocol;
using AiNative.Multiplayer.Protocol.Serialization;
using AiNative.Multiplayer.Protocol.Wire;
using AiNative.Server.Protocol.Messages;
using AiNative.Server.Protocol.Wire;
using AiNative.Server.TestClient;
using Google.Protobuf;

namespace AiNative.Server.Tests.Protocol;

/// <summary>Map the control actor and process tests' JSON fixtures to real server protocol frames.</summary>
internal static class TestWire
{
    internal static ServerEnvelope Body(string type, JsonElement payload)
    {
        var envelope = new JsonObject { [JsonNamingPolicy.CamelCase.ConvertName(type)] = ToWireObject(payload) };
        return JsonParser.Default.Parse<ServerEnvelope>(envelope.ToJsonString());
    }

    internal static JsonElement Payload(ServerEnvelope envelope)
    {
        var name = JsonNamingPolicy.CamelCase.ConvertName(envelope.BodyCase.ToString());
        var json = JsonNode.Parse(JsonFormatter.Default.Format(envelope))!.AsObject();
        return JsonSerializer.SerializeToElement(ToFixtureObject(json[name]!.AsObject()));
    }

    private static bool IsUuid(string key) => key is "controlEpoch" or "roomId" or "allocationId" or "playerId"
        or "workerBootId" or "gatewayBootId" or "connectionId" or "roomIncarnation" or "membershipOperationId" or "reconciliationId";

    private static JsonObject ToWireObject(JsonElement body)
    {
        var result = new JsonObject();
        foreach (var member in body.EnumerateObject())
        {
            var (key, value) = (member.Name, member.Value);
            if (value.ValueKind == JsonValueKind.Null)
            { result[key + "Null"] = true; }
            else if (IsUuid(key))
            { result[key] = WireUuid.Encode(value.GetGuid()).ToBase64(); }
            else if (key == "rooms" || key == "workers")
            {
                var items = new JsonArray();
                foreach (var entry in value.EnumerateArray())
                { items.Add(ToWireObject(entry)); }
                result[key] = new JsonObject { ["items"] = items };
            }
            else if (key == "intent")
            {
                result[key] = value.GetProperty("type").GetString() == "Join"
                    ? new JsonObject { ["join"] = ToWireObject(value.GetProperty("match")) }
                    : new JsonObject { ["create"] = new JsonObject { ["gameId"] = value.GetProperty("gameId").GetString(), ["gameVersion"] = value.GetProperty("gameVersion").GetString() } };
            }
            else if (key == "command")
            { result[key] = GridWireJson.EncodeCommand(value).ToBase64(); }
            else if (key == "message")
            {
                var p = value.GetProperty("payload");
                var e = new Error { Code = p.GetProperty("code").GetString()! };
                var match = p.GetProperty("match");
                if (match.ValueKind == JsonValueKind.Null)
                { e.MatchNull = true; }
                else
                { e.Match = new() { ControlEpoch = WireUuid.Encode(match.GetProperty("controlEpoch").GetGuid()), RoomId = WireUuid.Encode(match.GetProperty("roomId").GetGuid()) }; }
                var client = new ClientEnvelope { ProtocolVersion = MultiplayerCodec.Version, RequestId = value.GetProperty("requestId").GetString()!, Error = e };
                result[key] = client.ToByteString().ToBase64();
            }
            else if (value.ValueKind == JsonValueKind.Object)
            { result[key] = ToWireObject(value); }
            else
            { result[key] = JsonNode.Parse(value.GetRawText()); }
        }
        return result;
    }

    private static JsonObject ToFixtureObject(JsonObject body)
    {
        var result = new JsonObject();
        foreach (var (key, value) in body)
        {
            if (key.EndsWith("Null", StringComparison.Ordinal))
            { result[key[..^4]] = null; }
            else if (IsUuid(key))
            { result[key] = ServerUuid.Read(ByteString.FromBase64((string)value!)).ToString("D"); }
            else if (key is "rooms" or "workers")
            {
                var items = new JsonArray();
                foreach (var item in value!["items"]?.AsArray() ?? new JsonArray())
                { items.Add(ToFixtureObject(item!.AsObject())); }
                result[key] = items;
            }
            else if (key == "intent")
            {
                if (value!["create"] is JsonObject create)
                {
                    var intent = create.DeepClone().AsObject();
                    intent["type"] = "Create";
                    result[key] = intent;
                }
                else
                { result[key] = new JsonObject { ["type"] = "Join", ["match"] = ToFixtureObject(value["join"]!.AsObject()) }; }
            }
            else if (key == "command")
            { result[key] = JsonSerializer.SerializeToNode(GridWireJson.DecodeCommand(ByteString.FromBase64((string)value!))); }
            else if (key == "message")
            {
                var client = ClientEnvelope.Parser.ParseFrom(ByteString.FromBase64((string)value!));
                result[key] = JsonSerializer.SerializeToNode(new
                {
                    protocolVersion = client.ProtocolVersion,
                    type = client.BodyCase.ToString(),
                    requestId = client.HasRequestId ? client.RequestId : null,
                    payload = ClientWireJson.WriteReply(client)
                });
            }
            else
            { result[key] = value is JsonObject obj ? ToFixtureObject(obj) : value?.DeepClone(); }
        }
        return result;
    }
}
