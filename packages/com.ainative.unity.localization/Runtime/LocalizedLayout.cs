#nullable enable
using System;
using UnityEngine;

namespace AiNative.Unity.Localization
{
    [DisallowMultipleComponent, RequireComponent(typeof(RectTransform))]
    public sealed class LocalizedLayout : MonoBehaviour
    {
        [Serializable]
        public struct Override
        {
            public string Language;
            public bool ReplaceSize, ReplaceOffset;
            public Vector2 SizeDelta;
            public Vector2 Offset;
            public bool MirrorPosition;
            public Sprite? Image;
        }

        public Override[] Overrides = Array.Empty<Override>();
        private GameLanguage? _language;
        private RectTransform _rect = null!;
        private Override _original;
        private Vector2 _min, _max, _pivot;
        private UnityEngine.UI.Image? _image;
        private bool _bound, _applied, _assignedImage;

        public void Bind(GameLanguage language)
        {
            OnDisable();
            _language = language;
            if (isActiveAndEnabled) { OnEnable(); }
        }

        private void OnEnable()
        {
            if (_language == null || _bound) { return; }
            _rect = (RectTransform)transform;
            _image = GetComponent<UnityEngine.UI.Image>();
            _bound = true;
            _language.Changed += Refresh;
            Refresh();
        }

        private void Refresh()
        {
            Restore();
            foreach (var item in Overrides)
            {
                if (item.Language != _language!.Current) { continue; }
                _min = _rect.anchorMin;
                _max = _rect.anchorMax;
                _pivot = _rect.pivot;
                _original = new Override
                {
                    ReplaceSize = item.ReplaceSize, ReplaceOffset = item.ReplaceOffset, MirrorPosition = item.MirrorPosition,
                    Offset = _rect.anchoredPosition, SizeDelta = _rect.sizeDelta, Image = _image == null ? null : _image.sprite
                };
                _applied = true;
                if (item.MirrorPosition)
                {
                    _rect.anchorMin = new Vector2(1 - _max.x, _min.y);
                    _rect.anchorMax = new Vector2(1 - _min.x, _max.y);
                    _rect.pivot = new Vector2(1 - _pivot.x, _pivot.y);
                }
                if (item.ReplaceSize) { _rect.sizeDelta = item.SizeDelta; }
                Vector2 offset = item.ReplaceOffset ? item.Offset : _original.Offset;
                if (item.MirrorPosition) { offset.x = -offset.x; }
                if (item.ReplaceOffset || item.MirrorPosition) { _rect.anchoredPosition = offset; }
                _assignedImage = _image != null && item.Image != null;
                if (_assignedImage) { _image!.sprite = item.Image; }
                return;
            }
        }

        private void Restore()
        {
            if (!_applied) { return; }
            _applied = false;
            if (_original.MirrorPosition)
            {
                _rect.anchorMin = _min;
                _rect.anchorMax = _max;
                _rect.pivot = _pivot;
            }
            if (_original.ReplaceSize) { _rect.sizeDelta = _original.SizeDelta; }
            if (_original.ReplaceOffset || _original.MirrorPosition) { _rect.anchoredPosition = _original.Offset; }
            if (_assignedImage && _image != null) { _image.sprite = _original.Image; }
        }

        private void OnDisable()
        {
            if (!_bound) { return; }
            _bound = false;
            _language!.Changed -= Refresh;
            Restore();
        }

        public void Unbind() { OnDisable(); _language = null; }

        public static bool TryReplace(ref GameObject current, GameObject prefab, Func<GameObject, GameObject, bool> transfer)
        {
            var staging = new GameObject("Inactive language layout", typeof(RectTransform));
            staging.SetActive(false);
            try
            {
                var next = Instantiate(prefab, staging.transform, false);
                if (!transfer(current, next)) { return false; }
                next.SetActive(false);
                next.transform.SetParent(current.transform.parent, false);
                next.transform.SetSiblingIndex(current.transform.GetSiblingIndex());
                bool active = current.activeSelf;
                current.SetActive(false);
                Destroy(current);
                current = next;
                next.SetActive(active);
                return true;
            }
            finally { Destroy(staging); }
        }
    }
}
