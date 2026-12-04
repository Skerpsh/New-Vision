// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PassthroughCameraSamples.MultiObjectDetection
{
    /// <summary>
    /// Virtual keyboard in the cyberdeck style (black glass, chamfered keys, Tektur, theme accent), typed by poking the
    /// keys with either index fingertip, the same way as the wrist panel. Opens in front of the head and stays put in the
    /// room while it is open. EN / RU layouts, digits, space, backspace; OK returns the text, ESC gives up.
    /// While it is open the wrist panel stays closed and pinches / gestures don't trigger anything else.
    /// </summary>
    public class NvKeyboard : MonoBehaviour
    {
        private const float Width = 1000f;
        private const float Height = 470f;
        private const float Scale = 0.00042f;   // m per canvas unit: 1000 units = 42 cm
        private const float Distance = 0.42f;
        private const float Drop = 0.16f;       // below eye height, like a laptop keyboard tilted up
        private const float KeyGap = 8f;
        private const float KeyHeight = 62f;
        private const float RowsTop = 120f;
        private const int MaxLength = 24;

        // Poke along the keyboard's normal, m (negative = in front, towards the user); same feel as the wrist panel
        private const float ArmDepth = -0.012f;
        private const float PressDepth = -0.002f;
        private const float HoverDepth = -0.05f;
        private const float BehindLimit = 0.04f;
        private const float RepeatGuard = 0.12f;

        private static readonly string[][] s_layouts =
        {
            new[] { "1234567890", "QWERTYUIOP", "ASDFGHJKL-", "ZXCVBNM.#" },
            new[] { "1234567890", "ЙЦУКЕНГШЩЗХ", "ФЫВАПРОЛДЖЭ", "ЯЧСМИТЬБЮЪ" }
        };
        private static readonly string[] s_layoutNames = { "EN", "RU" };
        private const string LayoutKey = "NewVision.KeyboardLayout";

        private enum KeyKind { Char, Space, Back, Layout, Ok, Cancel }

        private class Key
        {
            public KeyKind Kind;
            public int Row;
            public int Column;
            public RectTransform Rect;
            public Image Outline;
            public Image Fill;
            public Text Label;
            public float FlashUntil;
        }

        /// <summary>The keyboard is up (other hand input should stay quiet).</summary>
        public static bool IsOpen { get; private set; }

        private static NvKeyboard s_instance;

        private HandTracker m_hands;
        private Transform m_head;
        private RectTransform m_canvas;
        private CanvasGroup m_group;
        private Text m_title;
        private Text m_field;
        private Image m_fieldLine;
        private readonly List<Key> m_keys = new();
        private readonly Image[] m_cursors = new Image[2];
        private readonly bool[] m_armed = new bool[2];
        private float m_lastPress;

        private int m_layout;
        private string m_text = "";
        private Action<string> m_done;
        private Action m_cancel;
        private float m_openedAt;
        private float m_alpha;

        public void Init(HandTracker hands, Transform head)
        {
            m_hands = hands;
            m_head = head;
            s_instance = this;
            NvStyle.EnsureTheme();
            m_layout = Mathf.Clamp(PlayerPrefs.GetInt(LayoutKey, 0), 0, s_layouts.Length - 1);
            Build();
            NvStyle.ThemeChanged += Repaint;
        }

        private void OnDestroy()
        {
            NvStyle.ThemeChanged -= Repaint;
            if (s_instance == this)
            {
                s_instance = null;
                IsOpen = false;
            }
        }

        /// <summary>Opens the keyboard with a title and a starting text. Returns false if there is no keyboard.</summary>
        public static bool Open(string title, string text, Action<string> done, Action cancel = null)
        {
            if (s_instance == null)
            {
                return false;
            }
            s_instance.Show(title, text, done, cancel);
            return true;
        }

        public static void Close()
        {
            if (s_instance != null && IsOpen)
            {
                s_instance.Finish(false);
            }
        }

        private void Show(string title, string text, Action<string> done, Action cancel)
        {
            m_title.text = title.ToUpperInvariant();
            m_text = (text ?? "").Length > MaxLength ? text.Substring(0, MaxLength) : text ?? "";
            m_done = done;
            m_cancel = cancel;
            m_openedAt = Time.time;
            m_armed[0] = m_armed[1] = false;
            IsOpen = true;

            // In front of the head, level, a little below the eyes, tilted back to face the eyes
            var forward = Vector3.ProjectOnPlane(m_head.forward, Vector3.up);
            forward = forward.sqrMagnitude > 1e-4f ? forward.normalized : Vector3.forward;
            var position = m_head.position + forward * Distance + Vector3.down * Drop;
            m_canvas.SetPositionAndRotation(position, Quaternion.LookRotation(position - m_head.position, Vector3.up));
            m_canvas.gameObject.SetActive(true);
            Repaint();
            RefreshField();
            Debug.Log($"[NewVision] keyboard: open ({title})");
        }

        private void Finish(bool ok)
        {
            IsOpen = false;
            var done = m_done;
            var cancel = m_cancel;
            m_done = null;
            m_cancel = null;
            Debug.Log($"[NewVision] keyboard: {(ok ? "ok" : "cancel")}");
            if (ok)
            {
                done?.Invoke(m_text.Trim());
            }
            else
            {
                cancel?.Invoke();
            }
        }

        // ------------------------------------------------------------------ frame

        private void Update()
        {
            m_alpha = Mathf.MoveTowards(m_alpha, IsOpen ? 1f : 0f, Time.deltaTime / 0.15f);
            if (m_canvas == null)
            {
                return;
            }
            m_group.alpha = m_alpha;
            var eased = 1f - (1f - m_alpha) * (1f - m_alpha);
            m_canvas.localScale = new Vector3(Scale, Scale * Mathf.Max(0.02f, eased), Scale);
            if (m_alpha <= 0f)
            {
                if (m_canvas.gameObject.activeSelf)
                {
                    m_canvas.gameObject.SetActive(false);
                }
                return;
            }
            if (!IsOpen)
            {
                return;
            }
            // Forgotten open: gives up after a minute and a half untouched
            if (Time.time - Mathf.Max(m_openedAt, m_lastPress) > 90f)
            {
                Finish(false);
                return;
            }

            Key hovered = null;
            for (var hand = 0; hand < 2; hand++)
            {
                var key = PokeWith(hand);
                hovered ??= key;
            }
            var blink = Mathf.Repeat(Time.time * 1.6f, 1f) < 0.55f;
            m_fieldLine.color = NvStyle.WithAlpha(NvStyle.Accent, blink ? 1f : 0.35f);
            foreach (var key in m_keys)
            {
                var flash = Time.time < key.FlashUntil;
                var hover = key == hovered;
                key.Fill.color = flash ? NvStyle.Accent : hover ? NvStyle.WithAlpha(NvStyle.Accent, 0.22f) : NvStyle.Panel;
                key.Label.color = flash ? NvStyle.Background : KeyColor(key);
                key.Outline.color = hover || flash ? NvStyle.Accent : NvStyle.WithAlpha(KeyColor(key), 0.55f);
            }
        }

        /// <summary>One fingertip against the keyboard plane: hover, arm in front, press by pushing through.</summary>
        private Key PokeWith(int hand)
        {
            var tracked = m_hands.Get(hand);
            var cursor = m_cursors[hand];
            if (!tracked.Valid)
            {
                cursor.enabled = false;
                m_armed[hand] = false;
                return null;
            }
            var local = m_canvas.InverseTransformPoint(tracked.IndexTip);
            var depth = local.z * Scale;
            var point = new Vector2(local.x, local.y);
            var onBoard = Mathf.Abs(point.x) <= Width * 0.5f && Mathf.Abs(point.y) <= Height * 0.5f;
            if (!onBoard || depth < HoverDepth || depth > BehindLimit)
            {
                cursor.enabled = false;
                m_armed[hand] = depth < ArmDepth || !onBoard;
                return null;
            }
            cursor.enabled = true;
            cursor.rectTransform.anchoredPosition = point;
            var closeness = Mathf.InverseLerp(HoverDepth, PressDepth, depth);
            cursor.rectTransform.sizeDelta = Vector2.one * Mathf.Lerp(46f, 14f, closeness);
            cursor.color = NvStyle.WithAlpha(NvStyle.Accent, Mathf.Lerp(0.3f, 1f, closeness));

            var key = KeyAt(tracked.IndexTip);
            if (depth < ArmDepth)
            {
                m_armed[hand] = true;
            }
            else if (m_armed[hand] && depth > PressDepth && key != null && Time.time - m_lastPress > RepeatGuard &&
                     Time.time - m_openedAt > 0.3f)
            {
                m_armed[hand] = false;
                m_lastPress = Time.time;
                key.FlashUntil = Time.time + 0.15f;
                Press(key);
            }
            return key;
        }

        private Key KeyAt(Vector3 world)
        {
            foreach (var key in m_keys)
            {
                if (!key.Rect.gameObject.activeInHierarchy)
                {
                    continue;
                }
                Vector2 local = key.Rect.InverseTransformPoint(world);
                if (key.Rect.rect.Contains(local))
                {
                    return key;
                }
            }
            return null;
        }

        private void Press(Key key)
        {
            switch (key.Kind)
            {
                case KeyKind.Char:
                    if (m_text.Length < MaxLength)
                    {
                        m_text += key.Label.text;
                    }
                    break;
                case KeyKind.Space:
                    if (m_text.Length > 0 && m_text.Length < MaxLength && !m_text.EndsWith(" "))
                    {
                        m_text += " ";
                    }
                    break;
                case KeyKind.Back:
                    if (m_text.Length > 0)
                    {
                        m_text = m_text.Substring(0, m_text.Length - 1);
                    }
                    break;
                case KeyKind.Layout:
                    m_layout = (m_layout + 1) % s_layouts.Length;
                    PlayerPrefs.SetInt(LayoutKey, m_layout);
                    PlayerPrefs.Save();
                    Relabel();
                    break;
                case KeyKind.Ok:
                    if (m_text.Trim().Length > 0)
                    {
                        Finish(true);
                    }
                    return;
                case KeyKind.Cancel:
                    Finish(false);
                    return;
            }
            RefreshField();
        }

        private void RefreshField()
        {
            m_field.text = m_text.Length > 0 ? m_text : " ";
            // The caret sits right after the text
            var width = Mathf.Min(m_text.Length > 0 ? m_field.preferredWidth : 0f, Width - 80f);
            m_fieldLine.rectTransform.anchoredPosition = new Vector2(40f + width + 4f, -67f);
        }

        // ------------------------------------------------------------------ building

        private Color KeyColor(Key key) => key.Kind switch
        {
            KeyKind.Ok => NvStyle.Green,
            KeyKind.Cancel => NvStyle.Red,
            KeyKind.Char => NvStyle.Text,
            _ => NvStyle.Accent
        };

        private void Build()
        {
            var go = new GameObject("NvKeyboard", typeof(RectTransform), typeof(Canvas), typeof(CanvasGroup));
            go.transform.SetParent(transform, false);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 120;   // over everything else in the room
            NvStyle.Crisp(canvas, 2f);
            m_group = go.GetComponent<CanvasGroup>();
            m_canvas = (RectTransform)go.transform;
            m_canvas.sizeDelta = new Vector2(Width, Height);
            m_canvas.localScale = Vector3.one * Scale;

            var glass = NvStyle.ChamferImage("Glass", m_canvas, 26f, NvStyle.WithAlpha(NvStyle.Background, 0.88f));
            NvStyle.Stretch(glass.rectTransform);
            var outline = NvStyle.ChamferImage("Outline", m_canvas, 26f, NvStyle.Accent, false, 3f);
            NvStyle.Stretch(outline.rectTransform);
            var lines = NvStyle.ScanlineOverlay(m_canvas, 4f, Height);
            lines.raycastTarget = false;

            m_title = NvStyle.Label("Title", m_canvas, 20, NvStyle.Muted);
            NvStyle.Place(m_title.rectTransform, 40f, 14f, Width - 80f, 26f);

            // Text field: the typed text, a blinking caret, an accent rule under it
            m_field = NvStyle.Label("Field", m_canvas, 40, NvStyle.Text);
            NvStyle.Place(m_field.rectTransform, 40f, 42f, Width - 80f, 50f);
            m_fieldLine = NvStyle.Solid("Caret", m_canvas, NvStyle.Accent);
            m_fieldLine.rectTransform.anchorMin = m_fieldLine.rectTransform.anchorMax = new Vector2(0f, 1f);
            m_fieldLine.rectTransform.pivot = new Vector2(0f, 0.5f);
            m_fieldLine.rectTransform.sizeDelta = new Vector2(4f, 40f);
            var rule = NvStyle.Solid("Rule", m_canvas, NvStyle.Dim);
            NvStyle.Place(rule.rectTransform, 40f, 96f, Width - 80f, 2f);

            // Character rows, centred; the longest row sets the key width
            var longest = 0;
            foreach (var layout in s_layouts)
            {
                foreach (var row in layout)
                {
                    longest = Mathf.Max(longest, row.Length);
                }
            }
            var keyWidth = (Width - 80f - KeyGap * (longest - 1)) / longest;
            var rows = s_layouts[0].Length;
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < longest; c++)
                {
                    var key = AddKey(KeyKind.Char, "", 0f, RowsTop + r * (KeyHeight + KeyGap), keyWidth);
                    key.Row = r;
                    key.Column = c;
                }
            }

            // Bottom row: layout, space, backspace, ESC, OK
            var y = RowsTop + rows * (KeyHeight + KeyGap);
            var x = 40f;
            var unit = (Width - 80f - KeyGap * 4f) / 10f;
            AddKey(KeyKind.Layout, s_layoutNames[m_layout], x, y, unit * 1.4f);
            x += unit * 1.4f + KeyGap;
            AddKey(KeyKind.Space, "SPACE", x, y, unit * 4f);
            x += unit * 4f + KeyGap;
            AddKey(KeyKind.Back, "DEL", x, y, unit * 1.4f);
            x += unit * 1.4f + KeyGap;
            AddKey(KeyKind.Cancel, "ESC", x, y, unit * 1.4f);
            x += unit * 1.4f + KeyGap;
            AddKey(KeyKind.Ok, "OK", x, y, unit * 1.8f);

            for (var i = 0; i < 2; i++)
            {
                var cursor = NvStyle.ChamferImage("Cursor", m_canvas, 6f, NvStyle.Accent, false, 2f);
                cursor.rectTransform.anchorMin = cursor.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                cursor.enabled = false;
                m_cursors[i] = cursor;
            }

            Relabel();
            go.SetActive(false);
        }

        private Key AddKey(KeyKind kind, string label, float x, float y, float width)
        {
            var rect = NvStyle.Rect("Key", m_canvas);
            NvStyle.Place(rect, x, y, width, KeyHeight);
            var fill = NvStyle.ChamferImage("Fill", rect, 9f, NvStyle.Panel);
            NvStyle.Stretch(fill.rectTransform);
            var outline = NvStyle.ChamferImage("Outline", rect, 9f, NvStyle.Dim, false, 2f);
            NvStyle.Stretch(outline.rectTransform);
            var text = NvStyle.Label("Label", rect, kind == KeyKind.Char ? 30 : 22, NvStyle.Text, TextAnchor.MiddleCenter);
            NvStyle.Stretch(text.rectTransform);
            text.text = label;
            var key = new Key { Kind = kind, Rect = rect, Fill = fill, Outline = outline, Label = text };
            m_keys.Add(key);
            return key;
        }

        /// <summary>Puts the current layout's characters on the character keys, each row centred.</summary>
        private void Relabel()
        {
            var layout = s_layouts[m_layout];
            foreach (var key in m_keys)
            {
                if (key.Kind == KeyKind.Layout)
                {
                    key.Label.text = s_layoutNames[m_layout];
                    continue;
                }
                if (key.Kind != KeyKind.Char)
                {
                    continue;
                }
                var row = layout[key.Row];
                var active = key.Column < row.Length;
                key.Rect.gameObject.SetActive(active);
                if (!active)
                {
                    continue;
                }
                key.Label.text = row[key.Column].ToString();
                var width = key.Rect.sizeDelta.x;
                var rowWidth = row.Length * width + (row.Length - 1) * KeyGap;
                var x = (Width - rowWidth) * 0.5f + key.Column * (width + KeyGap);
                NvStyle.Place(key.Rect, x, RowsTop + key.Row * (KeyHeight + KeyGap), width, KeyHeight);
            }
        }

        private void Repaint()
        {
            if (m_canvas == null)
            {
                return;
            }
            foreach (var key in m_keys)
            {
                key.Outline.color = NvStyle.WithAlpha(KeyColor(key), 0.55f);
                key.Label.color = KeyColor(key);
            }
            m_title.color = NvStyle.Muted;
            m_field.color = NvStyle.Text;
        }
    }
}
