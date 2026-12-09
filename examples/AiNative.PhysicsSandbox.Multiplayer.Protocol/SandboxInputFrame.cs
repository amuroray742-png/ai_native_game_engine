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
        // All current sandbox buttons are clicks; a held movement bit would be added to this mask.
        public const ulong HoldMask = 0;
        public static ulong Bit(Button key) => 1UL << (int)key;
        public static bool IsControl(Button key) => key == Button.Pause || key == Button.Resume || key == Button.Restart;
        public static bool Has(Command frame, Button key) => (frame.Buttons & Bit(key)) != 0;

        public static void Press(Command frame, Button key, ulong body = 0, float x = 0, float z = 0)
        {
            if (key <= Button.None || key > Button.PushHorizontal || Has(frame, key))
            { throw new ArgumentOutOfRangeException(nameof(key)); }
            frame.Buttons |= Bit(key);
            if (body == 0)
            { return; }
            var target = new ButtonTarget { Button = key, Body = body };
            if (key == Button.PushHorizontal)
            { target.HorizontalX = x; target.HorizontalZ = z; }
            frame.Targets.Add(target);
        }

        // Enum order is the wire-defined order when multiple keys share a step.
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
            const ulong known = (1UL << ((int)Button.PushHorizontal + 1)) - 2;
            if (frame.Generation == 0 || !frame.HasTargetTick || frame.TargetTick < 1 ||
                frame.HasAction || frame.HasTarget || frame.HasHorizontalX || frame.HasHorizontalZ ||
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
