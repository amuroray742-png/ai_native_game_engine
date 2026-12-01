namespace AiNative.Multiplayer.Protocol.Messages
{
    public enum MessageDirection { ClientToServer, ServerToClient }
    public enum MessageError { None, InvalidMessage, UnsupportedProtocolVersion }
}
