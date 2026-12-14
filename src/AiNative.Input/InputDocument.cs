using System;
using System.Collections.Generic;

namespace AiNative.Input
{
    public sealed class PointerAction : InputActionKey
    {
        public PointerAction(string id) : base(id) { }
    }

    public sealed class GestureAction : InputActionKey
    {
        public GestureAction(string id) : base(id) { }
    }

    // 桌面构建工具和 Unity 序列化器交换的值。输入实例只使用验证后的副本。
    [Serializable]
    public struct ActionDefinition
    {
        public string Id;
        public string Symbol;
        public string Kind;
        public string Context;

        public InputActionKey Key() => Kind switch
        {
            "Button" => new ButtonAction(Id),
            "Axis" => new AxisAction(Id),
            "Vector2" => new VectorAction(Id),
            "Pointer" => new PointerAction(Id),
            "Gesture" => new GestureAction(Id),
            _ => throw new FormatException("Unknown action kind: " + Kind)
        };
    }

    [Serializable]
    public struct BindingDefinition
    {
        public string BindingId;
        public string ActionId;
        public string Device;
        public string Control;
        public string? Group;
        public string? Part;
        public int Priority;
    }

    [Serializable]
    public struct DeviceParameters
    {
        public string ActionId;
        public string Device;
        public float Sensitivity;
        public float DeadZone;
    }

    [Serializable]
    public struct ActionPolicy
    {
        public string ActionId;
        public string Merge;
        public string BufferPolicy;
        public int Capacity;
        public float Duration;
        public string Unit;
        public string Resume;

        internal void Define(PlayerInputState player, InputActionKey key, string context)
        {
            MergeMode merge = Merge switch
            {
                "AnyHeld" when key is ButtonAction => MergeMode.Strongest,
                "Strongest" when !(key is ButtonAction) => MergeMode.Strongest,
                "Priority" => MergeMode.Priority,
                "Delta" => MergeMode.Delta,
                _ => throw new FormatException("Invalid merge: " + Merge)
            };
            ResumeMode resume = Resume switch
            {
                "WaitForNeutral" => ResumeMode.WaitForNeutral,
                "OnNextValue" => ResumeMode.OnNextValue,
                _ => throw new FormatException("Invalid resume: " + Resume)
            };
            PressPolicy? policy = null;
            if (BufferPolicy != "Disabled")
            {
                FullBuffer full = BufferPolicy switch
                {
                    "KeepLatest" => FullBuffer.KeepLatest,
                    "KeepOldest" => FullBuffer.KeepOldest,
                    _ => throw new FormatException("Invalid buffer: " + BufferPolicy)
                };
                policy = Unit switch
                {
                    "Milliseconds" => new PressPolicy(BufferMode.Seconds, Duration / 1000d, Capacity, full),
                    "Steps" => new PressPolicy(BufferMode.Steps, Duration, Capacity, full),
                    _ => throw new FormatException("Invalid duration unit: " + Unit)
                };
            }
            player.Define(key, context, merge, policy, resume);
        }
    }

    [Serializable]
    public sealed class InputDocument
    {
        public int SchemaVersion;
        public string Version = "";
        public ActionDefinition[] Actions = Array.Empty<ActionDefinition>();
        public BindingDefinition[] Bindings = Array.Empty<BindingDefinition>();
        public DeviceParameters[] Parameters = Array.Empty<DeviceParameters>();
        public ActionPolicy[] Policies = Array.Empty<ActionPolicy>();

        public InputDocument Copy() => new InputDocument
        {
            SchemaVersion = SchemaVersion,
            Version = Version,
            Actions = (ActionDefinition[])Actions.Clone(),
            Bindings = (BindingDefinition[])Bindings.Clone(),
            Parameters = (DeviceParameters[])Parameters.Clone(),
            Policies = (ActionPolicy[])Policies.Clone()
        };

        public void Configure(PlayerInputState player, IReadOnlyList<InputActionKey> keys)
        {
            var byId = new Dictionary<string, InputActionKey>(StringComparer.Ordinal);
            foreach (InputActionKey key in keys)
            { byId.Add(key.Id, key); }
            if (byId.Count != Actions.Length)
            { throw new FormatException("Action count changed. Regenerate GameActions."); }
            var policies = new Dictionary<string, ActionPolicy>();
            foreach (ActionPolicy policy in Policies)
            { policies.Add(policy.ActionId, policy); }
            foreach (ActionDefinition action in Actions)
            {
                if (!byId.TryGetValue(action.Id, out InputActionKey key) || key.GetType() != action.Key().GetType())
                {
                    throw new FormatException("Regenerate GameActions: " + action.Id);
                }
                if (policies.TryGetValue(action.Id, out ActionPolicy policy))
                {
                    policy.Define(player, key, action.Context);
                }
                else
                { player.Define(key, action.Context); }
            }
        }
    }
}
