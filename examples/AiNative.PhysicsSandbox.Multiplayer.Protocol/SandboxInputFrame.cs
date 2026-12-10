using System;
using AiNative.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using Button = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Multiplayer.Protocol
{
    public static class SandboxInputFrame
    {
        public const int MaximumLead = 60;
        public const ulong MoveMask = 1UL << (int)Button.Move;
        public const ulong JumpMask = 1UL << (int)Button.Jump;
        public const ulong ArenaMask = MoveMask | JumpMask;

        public static void QuantizeStick(float x, float z, out int stickX, out int stickZ)
        {
            double length = Math.Max(1, Math.Sqrt((double)x * x + (double)z * z));
            stickX = (int)(x / length * 100);
            stickZ = (int)(z / length * 100);
        }

        internal static bool ValidStick(int x, int z) =>
            x >= -100 && x <= 100 && z >= -100 && z <= 100 && x * x + z * z <= 10000;

        public static void SetStick(Command frame, int x, int z)
        {
            if (!ValidStick(x, z))
            { throw new ArgumentOutOfRangeException(nameof(x)); }
            frame.Buttons = x == 0 && z == 0 ? frame.Buttons & ~MoveMask : frame.Buttons | MoveMask;
            frame.StickX = x;
            frame.StickZ = z;
        }

        public static ulong Bit(Button key) => 1UL << (int)key;
        public static bool Has(Command frame, Button key) => (frame.Buttons & Bit(key)) != 0;

        public static void Press(Command frame, Button key)
        {
            if (key != Button.Jump || Has(frame, key))
            { throw new ArgumentOutOfRangeException(nameof(key)); }
            frame.Buttons |= JumpMask;
        }

        internal static void Validate(Command frame)
        {
            bool moving = Has(frame, Button.Move);
            if (frame.Generation == 0 || !frame.HasTargetTick || frame.TargetTick < 1 || frame.HasAction ||
                (frame.Buttons & ~ArenaMask) != 0 || !ValidStick(frame.StickX, frame.StickZ) ||
                moving != (frame.StickX != 0 || frame.StickZ != 0))
            { throw new ProtocolException("InvalidMessage", "Invalid arena input frame."); }
        }
    }
}
