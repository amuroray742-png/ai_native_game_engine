using System;
using System.Collections.Generic;
using AiNative.Hosting;
using AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire;
using Button = AiNative.PhysicsSandbox.Multiplayer.Protocol.Wire.Action;

namespace AiNative.PhysicsSandbox.Multiplayer.Protocol
{
    public static class SandboxInputFrame
    {
        public const int MaximumLead = 60;
        // Free-play commands are pulses. The arena's analogue stick is a held button.
        public const ulong HoldMask = 0;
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
        public static bool IsControl(Button key) => key == Button.Pause || key == Button.Resume || key == Button.Restart;
        public static bool Has(Command frame, Button key) => (frame.Buttons & Bit(key)) != 0;

        public static void Press(Command frame, Button key, ulong body = 0, float x = 0, float z = 0)
        {
            if (key <= Button.None || (key > Button.PushHorizontal && key != Button.Jump) || Has(frame, key))
            { throw new ArgumentOutOfRangeException(nameof(key)); }
            frame.Buttons |= Bit(key);
            if (body == 0)
            { return; }
            var target = new ButtonTarget { Button = key, Body = body };
            if (key == Button.PushHorizontal)
            { target.HorizontalX = x; target.HorizontalZ = z; }
            frame.Targets.Add(target);
        }

        // Enumerates free-play button events in wire order. The arena reads the continuous stick directly.
        public static IEnumerable<Command> Actions(Command frame)
        {
            if (!frame.HasButtons)
            { yield return frame; yield break; }
            for (var key = Button.SpawnSphere; key <= Button.PushHorizontal; key++)
            {
                if (!Has(frame, key))
                { continue; }
                var action = new Command { Action = key, Generation = frame.Generation };
                foreach (var target in frame.Targets)
                {
                    if (target.Button != key)
                    { continue; }
                    action.Target = target.Body;
                    if (target.HasHorizontalX)
                    { action.HorizontalX = target.HorizontalX; }
                    if (target.HasHorizontalZ)
                    { action.HorizontalZ = target.HorizontalZ; }
                    break;
                }
                yield return action;
            }
        }

        internal static void Validate(Command frame)
        {
            const ulong known = (1UL << ((int)Button.Move + 1)) - 2 | JumpMask;
            bool moving = Has(frame, Button.Move);
            if (frame.Generation == 0 || !frame.HasTargetTick || frame.TargetTick < 1 ||
                frame.HasAction || frame.HasTarget || frame.HasHorizontalX || frame.HasHorizontalZ ||
                !ValidStick(frame.StickX, frame.StickZ) || moving != (frame.StickX != 0 || frame.StickZ != 0) ||
                ((frame.Buttons & ArenaMask) != 0 && (frame.Buttons & ~ArenaMask) != 0) ||
                (frame.HasPushTick && frame.PushTick < 1) || (frame.Buttons & ~known) != 0)
            { throw Invalid(); }
            ulong targeted = 0;
            foreach (var target in frame.Targets)
            {
                if ((!SandboxWire.IsPush(target.Button) && target.Button != Button.Remove) ||
                    !Has(frame, target.Button) || (targeted & Bit(target.Button)) != 0 || target.Body == 0)
                { throw Invalid(); }
                targeted |= Bit(target.Button);
            }
            foreach (var action in Actions(frame))
            {
                SandboxWire.ValidateAction(action);
                if (IsControl(action.Action) && frame.Buttons != Bit(action.Action))
                { throw Invalid(); }
            }
        }

        private static ProtocolException Invalid() => new ProtocolException("InvalidMessage", "Invalid sandbox input frame.");
    }
}
