using System;
using System.Threading;
using AiNative.UnityCore.Exceptions;
using AiNative.UnityCore.Interfaces;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.UnityCore.ThreeC
{
    /// <summary>第一人称移动与环顾的计算接口。游戏提供碰撞查询，并应用返回的候选位置。</summary>
    public interface IFirstPersonControls
    {
        Vector2 Motion(Vector2 axes, float yawDegrees, float seconds, float metresPerSecond);
        Vector2 Look(Vector2 angles, Vector2 drag, float horizontalSensitivity, float pitchMin, float pitchMax, float yawLimit = 180);
        /// <summary>在水平面上按短距离子步检查可站立位置，返回沿障碍物滑动后的候选位置。</summary>
        Vector2 Slide(Vector2 origin, Vector2 displacement, Func<float, float, bool> canStand);
    }

    public sealed class FirstPersonModule : IModule, IFirstPersonControls
    {
        public string GetModuleName() => "AiNative.UnityCore.ThreeC";
        public void OnRegister(ICore core) => core.RegisterInterface<IFirstPersonControls, FirstPersonModule>(this);
        public UniTask<UniCoreException> Initialize(ICore core, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return UniTask.FromResult<UniCoreException>(null);
        }
        public void AfterInitialize(ICore core) { }
        public UniTask<UniCoreException> Start(ICore core, CancellationToken token) => Initialize(core, token);
        public void AfterStart(ICore core) { }
        public void Shut(ICore core) { }

        public Vector2 Motion(Vector2 axes, float yawDegrees, float seconds, float metresPerSecond)
        {
            var input = Vector2.ClampMagnitude(axes, 1);
            var v = Quaternion.Euler(0, yawDegrees, 0) * new Vector3(input.x, 0, input.y);
            return new Vector2(v.x, v.z) * (metresPerSecond * Mathf.Clamp(seconds, 0, .1f));
        }

        // 环顾角度使用 Unity 的偏航角和俯仰角，单位为度。拖动使用逻辑像素，Y 轴向上。
        public Vector2 Look(Vector2 angles, Vector2 drag, float horizontalSensitivity, float pitchMin, float pitchMax, float yawLimit = 180)
        {
            float yaw = angles.x + drag.x * horizontalSensitivity * Mathf.Rad2Deg;
            yaw = yawLimit >= 180 ? Mathf.DeltaAngle(0, yaw) : Mathf.Clamp(yaw, -yawLimit, yawLimit);
            return new Vector2(yaw, Mathf.Clamp(angles.y - drag.y * .003f * Mathf.Rad2Deg, pitchMin, pitchMax));
        }

        public Vector2 Slide(Vector2 origin, Vector2 displacement, Func<float, float, bool> canStand)
        {
            // 分段降低跨过窄障碍的可能。逐轴尝试，使碰到一轴的墙时还能沿另一轴移动。
            int count = Mathf.Max(1, Mathf.CeilToInt(displacement.magnitude / .08f));
            var step = displacement / count;
            for (int i = 0; i < count; i++)
            {
                if (canStand(origin.x + step.x, origin.y)) origin.x += step.x;
                if (canStand(origin.x, origin.y + step.y)) origin.y += step.y;
            }
            return origin;
        }
    }
}
