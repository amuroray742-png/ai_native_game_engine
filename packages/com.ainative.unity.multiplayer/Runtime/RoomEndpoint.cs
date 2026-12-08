namespace AiNative.Unity.Multiplayer
{
    public static class RoomEndpoint
    {
        public static bool TryParse(string hostText, string portText, out string host, out int port)
        {
            host = hostText.Trim();
            return int.TryParse(portText, out port) && port >= 1 && port <= 65535 && host.Length > 0;
        }
    }
}
