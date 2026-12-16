#nullable enable
using UnityEngine;

namespace AiNative.UnityCore.Input.UI
{
    [DisallowMultipleComponent]
    public sealed class ControlId : MonoBehaviour
    {
        public string Id { get; private set; } = "";
        public static void Assign(Component target, string id)
        {
            var marker = target.GetComponent<ControlId>();
            if (marker == null) { marker = target.gameObject.AddComponent<ControlId>(); }
            marker.Id = id;
        }
    }
}
