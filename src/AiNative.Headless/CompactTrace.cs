using System.Collections.Generic;
using System.Text.Json;
using AiNative.Hosting;

namespace AiNative.Headless
{
    /// <summary>长局诊断只改变检查点保留策略。完整回放和比较仍走原有 v2 入口。</summary>
    internal static class CompactTrace
    {
        internal static JsonElement Run(CliOptions options, IHostedGame game, CommandFile commands,
            HostTraceRecorder recorder, CliResponse response)
        {
            response.InitialCheckpoint = recorder.InitialCheckpoint;
            var recent = new Queue<JsonElement>();
            var samples = new List<JsonElement>();
            int advances = 0;
            try
            {
                foreach (CommandOperation operation in commands.Operations)
                {
                    response.Operation = recorder.Count;
                    JsonElement checkpoint;
                    if (operation.Command is JsonElement command)
                    {
                        checkpoint = recorder.Submitted(command, game.Submit(command));
                    }
                    else
                    {
                        checkpoint = recorder.Advanced(game.Advance());
                        advances++;
                    }
                    response.LastVerified = checkpoint;
                    response.Accepted = recorder.Accepted;
                    response.Rejected = recorder.Rejected;
                    if (options.TraceMode == "tail")
                    {
                        recent.Enqueue(checkpoint);
                        if (recent.Count > options.TraceSize)
                        { recent.Dequeue(); }
                    }
                    else if (options.TraceMode == "digest")
                    {
                        samples.Add(JsonSerializer.SerializeToElement(new
                        {
                            operationIndex = recorder.Count - 1,
                            stateHash = checkpoint.GetProperty("stateHash"),
                            resultHash = JsonData.Hash(checkpoint.GetProperty("result"))
                        }));
                    }
                    else if (!operation.Command.HasValue && advances % options.TraceSize == 0)
                    {
                        samples.Add(JsonSerializer.SerializeToElement(new
                        {
                            operationIndex = recorder.Count - 1,
                            snapshot = recorder.FinishSnapshot()
                        }));
                    }
                }
                JsonElement final = recorder.FinishSnapshot();
                response.Observation = game.Observe();
                response.Operation = null;
                return final;
            }
            finally
            {
                // 故障后只读已验证的前缀，不再访问模拟对象。
                response.Checkpoints.AddRange(recent);
                response.Data = JsonData.Write(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("trace", options.Required("--trace"));
                    writer.WriteNumber("verifiedOperations", recorder.Count);
                    if (options.TraceMode == "interval")
                    {
                        writer.WritePropertyName("initialSnapshot");
                        recorder.InitialSnapshot.WriteTo(writer);
                        writer.WritePropertyName("commands");
                        commands.Json.WriteTo(writer);
                    }
                    writer.WritePropertyName("samples");
                    JsonSerializer.Serialize(writer, samples);
                    writer.WriteEndObject();
                });
            }
        }
    }
}
