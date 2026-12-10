#nullable enable
using UnityEngine;

namespace AiNative.Examples.PhysicsPlay
{
    internal sealed class SandboxArenaCamera
    {
        private Camera? _camera;
        private Vector3 _originalPosition;
        private Quaternion _originalRotation;
        private bool _matchView;
        private float _originalSize;
        private Rect _lastScreen, _lastPlayArea;
        private Bounds _lastFloor;

        internal void Fit(Camera camera, RectTransform panel, Bounds floor, bool matchView = false)
        {
            Rect screen = camera.pixelRect;
            Rect safe = Screen.safeArea;
            // Both HUDs use a screen-space overlay canvas.
            var area = Rect.MinMaxRect(Mathf.Max(screen.xMin, safe.xMin), Mathf.Max(screen.yMin, safe.yMin),
                Mathf.Min(screen.xMax, safe.xMax), Mathf.Min(screen.yMax, safe.yMax));
            if (matchView)
            {
                float headerBottom = RectTransformUtility.WorldToScreenPoint(null, panel.TransformPoint(panel.rect.min)).y;
                area.yMax = Mathf.Min(area.yMax, headerBottom);
            }
            else
            {
                float panelRight = RectTransformUtility.WorldToScreenPoint(null, panel.TransformPoint(panel.rect.max)).x;
                area.xMin = Mathf.Max(area.xMin, panelRight);
            }
            if (area.width <= 1 || area.height <= 1) { return; }
            if (_camera == camera && _matchView == matchView && _lastScreen == screen && _lastPlayArea == area && _lastFloor == floor) { return; }
            if (_camera != camera || _matchView != matchView)
            {
                Restore();
                _camera = camera;
                _originalPosition = camera.transform.position;
                _originalRotation = camera.transform.rotation;
                _originalSize = camera.orthographicSize;
                _matchView = matchView;
                if (matchView) { camera.transform.rotation = Quaternion.Euler(52, 0, 0); }
            }
            _lastScreen = screen;
            _lastPlayArea = area;
            _lastFloor = floor;

            // Include the spawn height and keep a five-percent margin on each side.
            var bounds = floor;
            bounds.Encapsulate(floor.max + Vector3.up * 4.5f);
            Transform rig = camera.transform;
            float width = ProjectedSize(bounds.size, rig.right);
            float height = ProjectedSize(bounds.size, rig.up);
            float unitsPerPixel = Mathf.Max(width / area.width, height / area.height) / .9f;
            camera.orthographicSize = unitsPerPixel * screen.height / 2;
            Vector2 offset = (screen.center - area.center) * unitsPerPixel;
            float depth = matchView ? bounds.size.magnitude + 2 : Vector3.Dot(bounds.center - _originalPosition, rig.forward);
            rig.position = bounds.center - rig.forward * depth + rig.right * offset.x + rig.up * offset.y;
        }

        private static float ProjectedSize(Vector3 size, Vector3 axis) =>
            size.x * Mathf.Abs(axis.x) + size.y * Mathf.Abs(axis.y) + size.z * Mathf.Abs(axis.z);

        internal void Restore()
        {
            if (_camera != null)
            {
                _camera.transform.position = _originalPosition;
                _camera.transform.rotation = _originalRotation;
                _camera.orthographicSize = _originalSize;
            }
            _camera = null;
        }
    }
}
