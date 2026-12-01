using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiNative.Server.Configuration;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Runner describe --scenario <scenario> | Server <deployment.local.json> <certificate directory>");
    return 2;
}

string templatePath = Path.GetFullPath(args[0]);
using JsonDocument template = JsonDocument.Parse(File.ReadAllBytes(templatePath));
using JsonDocument description = JsonDocument.Parse(Console.OpenStandardInput());
if (description.RootElement.GetProperty("code").GetString() != "ScenarioDescribed")
{
    Console.Error.WriteLine("Expected a successful Runner describe --scenario result on stdin.");
    return 2;
}
JsonElement scenario = description.RootElement.GetProperty("data");
var services = new JsonArray();
foreach (JsonElement entry in template.RootElement.GetProperty("services").EnumerateArray())
{
    var service = JsonObject.Create(entry)!;
    string id = entry.GetProperty("serviceId").GetString()!;
    using var certificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(args[1], id + ".cer"));
    service["certificateSha256"] = certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
    if (entry.GetProperty("role").GetString() == "game")
    {
        service["gameId"] = scenario.GetProperty("gameId").GetString();
        service["gameVersion"] = scenario.GetProperty("gameVersion").GetInt32().ToString(CultureInfo.InvariantCulture);
        service["configurationDigest"] = scenario.GetProperty("configurationDigest").GetString();
    }
    services.Add(service);
}
var deployment = new JsonObject { ["version"] = 1, ["services"] = services };
byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(deployment, new JsonSerializerOptions { WriteIndented = true });
DeploymentConfiguration.Parse(utf8);
using Stream output = Console.OpenStandardOutput();
output.Write(utf8);
return 0;
