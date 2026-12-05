// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PassthroughCameraSamples.MultiObjectDetection
{
    /// <summary>
    /// Virtual keyboard in the cyberdeck style, typed by poking the keys with either index fingertip, the same way as the
    /// wrist panel. Opens in front of the head and stays put in the room while it is open. EN / RU layouts, digits,
    /// space, backspace; OK returns the text, ESC gives up.
    /// It behaves like a piece of the same old hardware as the panel: it switches on like a CRT (a bright line opening
    /// into the picture) and off the same way, its labels decode from noise, every key press tears the picture a little
    /// (NvGlitch, by the FX level), a fresh letter flickers in, an empty OK or a full field shakes it, and now and then it
    /// glitches on its own. While it is open the wrist panel stays closed and pinches / gestures don't trigger anything.
    /// </summary>
    public class NvKeyboard : MonoBehaviour
    {
        private const float Width = 1000f;
        private const float Height = 490f;
        private const float Scale = 0.00042f;   // m per canvas unit: 1000 units = 42 cm
        private const float Distance = 0.42f;
        private const float Drop = 0.16f;       // below eye height, like a laptop keyboard tilted up
        private const float KeyGap = 8f;
        private const float KeyHeight = 62f;
        private const float RowsTop = 140f;
        private const int MaxLength = 24;

        private const float OpenSeconds = 0.24f;
        private const float CloseSeconds = 0.12f;
        private const float DecodeSeconds = 0.35f;
        private const float LetterFlickerSeconds = 0.14f;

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
        private const string Noise = "#$%&*+<>/|=01ABCDEFXZ";

        private enum KeyKind { Char, Space, Back, Layout, Ok, Cancel }

        private class Key
        {
            public KeyKind Kind;
            public int Row;
            public int Column;
            public string Text;
            public RectTransform Rect;
            public RectTransform Face;   // what moves when pressed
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
        private RectTransform m_content;
        private CanvasGroup m_group;
        private NvGlitch m_glitch;
        private Image m_beam;
        private Image m_outline;
        private Image m_lamp;
        private Text m_tag;
        private Text m_title;
        private Text m_counter;
        private Text m_field;
        private Image m_caret;
        private NvBrackets m_fieldBrackets;
        private readonly List<Key> m_keys = new();
        private readonly Image[] m_cursors = new Image[2];
        private readonly bool[] m_armed = new bool[2];
        private float m_lastPress;

        private int m_layout;
        private string m_titleText = "";
        private string m_text = "";
        private Action<string> m_done;
        private Action m_cancel;
        private float m_openedAt;
        private float m_decodeFrom = -10f;
        private float m_letterAt = -10f;
        private float m_alpha;
        private float m_nextIdleGlitch;
        private float m_shakeUntil;

        public void Init(HandTracker hands, Transform head)
        {
            m_hands = hands;
            m_head = head;
            s_instance = this;
            NvStyle.EnsureTheme();
            m_layout = Mathf.Clamp(PlayerPrefs.GetInt(LayoutKey, 0), 0, s_layouts.Length - 1);
            Build();
        }

        private void OnDestroy()
        {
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
            m_titleText = (title ?? "").ToUpperInvariant();
            text ??= "";
            m_text = text.Length > MaxLength ? text.Substring(0, MaxLength) : text;
            m_done = done;
            m_cancel = cancel;
            m_openedAt = Time.time;
            m_decodeFrom = Time.time;
            m_nextIdleGlitch = Time.time + UnityEngine.Random.Range(3f, 7f);
            m_armed[0] = m_armed[1] = false;
            IsOpen = true;

            // In front of the head, level, a little below the eyes, tilted back to face the eyes
            var forward = Vector3.ProjectOnPlane(m_head.forward, Vector3.up);
            forward = forward.sqrMagnitude > 1e-4f ? forward.normalized : Vector3.forward;
            var position = m_head.position + forward * Distance + Vector3.down * Drop;
            m_canvas.SetPositionAndRotation(position, Quaternion.LookRotation(position - m_head.position, Vector3.up));
            m_canvas.gameObject.SetActive(true);
            m_glitch.Pulse(OpenSeconds + 0.15f, 0.9f);
            Debug.Log($"[NewVision] keyboard: open ({title})");
        }

        private void Finish(bool ok)
        {
            IsOpen = false;
            var done = m_done;
            var cancel = m_cancel;
            m_done = null;
            m_cancel = null;
            m_glitch.Pulse(CloseSeconds + 0.08f, 0.9f);
            foreach (var cursor in m_cursors)
            {
                cursor.enabled = false;
            }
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
            if (m_canvas == null)
            {
                return;
            }
            // Old monitor switching on / off: a bright line opens up into the picture, or the picture collapses into it
            m_alpha = Mathf.MoveTowards(m_alpha, IsOpen ? 1f : 0f, Time.deltaTime / (IsOpen ? OpenSeconds : CloseSeconds));
            if (m_alpha <= 0f)
            {
                if (m_canvas.gameObject.activeSelf)
                {
                    m_canvas.gameObject.SetActive(false);
                }
                return;
            }
            var eased = 1f - (1f - m_alpha) * (1f - m_alpha) * (1f - m_alpha);
            m_content.localScale = new Vector3(Mathf.Lerp(1.06f, 1f, eased), Mathf.Max(0.015f, eased), 1f);
            m_group.alpha = Mathf.Clamp01(m_alpha * 3f);
            m_beam.enabled = m_alpha < 0.999f;
            m_beam.color = NvStyle.WithAlpha(NvStyle.Text, 1f - eased);

            // A wrong move (OK on nothing, typing into a full field): the picture shakes sideways for a moment
            var shake = Time.time < m_shakeUntil ? Mathf.Sin(Time.time * 90f) * 10f * (m_shakeUntil - Time.time) / 0.25f : 0f;
            m_content.anchoredPosition = new Vector2(shake, 0f);

            if (IsOpen && Time.time >= m_nextIdleGlitch)
            {
                // Now and then the old hardware hiccups by itself
                m_nextIdleGlitch = Time.time + UnityEngine.Random.Range(3f, 8f);
                m_glitch.Pulse(UnityEngine.Random.Range(0.06f, 0.14f), UnityEngine.Random.Range(0.15f, 0.35f));
            }

            Key hovered = null;
            if (IsOpen)
            {
                // Forgotten open: gives up after a minute and a half untouched
                if (Time.time - Mathf.Max(m_openedAt, m_lastPress) > 90f)
                {
                    Finish(false);
                    return;
                }
                for (var hand = 0; hand < 2; hand++)
                {
                    var key = PokeWith(hand);
                    hovered ??= key;
                }
            }
            Paint(hovered);
        }

        private void Paint(Key hovered)
        {
            var decode = Mathf.Clamp01((Time.time - m_decodeFrom) / DecodeSeconds);
            var accent = NvStyle.Accent;
            m_outline.color = NvStyle.WithAlpha(accent, 0.85f);
            m_tag.color = accent;
            m_lamp.color = NvStyle.WithAlpha(accent, Mathf.Repeat(Time.time * 1.2f, 1f) < 0.5f ? 1f : 0.25f);
            m_title.text = NvStyle.Decode(m_titleText, decode);
            m_title.color = NvStyle.Muted;
            m_counter.text = $"{m_text.Length:00}/{MaxLength}";
            m_counter.color = m_text.Length >= MaxLength ? NvStyle.Red : NvStyle.Muted;
            m_fieldBrackets.color = NvStyle.WithAlpha(accent, 0.7f);

            // The last letter typed flickers through noise before it settles
            var shown = m_text;
            if (shown.Length > 0 && Time.time - m_letterAt < LetterFlickerSeconds && shown[^1] != ' ')
            {
                shown = shown.Substring(0, shown.Length - 1) + Noise[UnityEngine.Random.Range(0, Noise.Length)];
            }
            m_field.text = shown.Length > 0 ? shown : " ";
            m_field.color = NvStyle.Text;
            var width = Mathf.Min(m_text.Length > 0 ? m_field.preferredWidth : 0f, Width - 120f);
            m_caret.rectTransform.anchoredPosition = new Vector2(60f + width + 4f, -86f);
            m_caret.color = NvStyle.WithAlpha(accent, Mathf.Repeat(Time.time * 1.6f, 1f) < 0.55f ? 1f : 0.2f);

            foreach (var key in m_keys)
            {
                var flash = Time.time < key.FlashUntil;
                var hover = key == hovered;
                var color = KeyColor(key);
                key.Fill.color = flash ? color : hover ? NvStyle.WithAlpha(color, 0.2f) : NvStyle.Panel;
                key.Outline.color = flash || hover ? color : NvStyle.WithAlpha(color, 0.45f);
                key.Label.color = flash ? NvStyle.Background : color;
                key.Label.text = key.Kind == KeyKind.Char ? NvStyle.Decode(key.Text, decode) : NvStyle.Decode(key.Text, decode);
                // Pressed keys sink a little
                key.Face.localScale = Vector3.one * (flash ? 0.92f : 1f);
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
                     Time.time - m_openedAt > OpenSeconds + 0.1f)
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
                    if (m_text.Length >= MaxLength)
                    {
                        Refuse();
                        return;
                    }
                    m_text += key.Text;
                    m_letterAt = Time.time;
                    m_glitch.Pulse(0.07f, 0.2f);
                    break;
                case KeyKind.Space:
                    if (m_text.Length > 0 && m_text.Length < MaxLength && !m_text.EndsWith(" "))
                    {
                        m_text += " ";
                    }
                    m_glitch.Pulse(0.07f, 0.2f);
                    break;
                case KeyKind.Back:
                    if (m_text.Length > 0)
                    {
                        m_text = m_text.Substring(0, m_text.Length - 1);
                    }
                    m_glitch.Pulse(0.1f, 0.3f);
                    break;
                case KeyKind.Layout:
                    m_layout = (m_layout + 1) % s_layouts.Length;
                    PlayerPrefs.SetInt(LayoutKey, m_layout);
                    PlayerPrefs.Save();
                    Relabel();
                    m_decodeFrom = Time.time;   // the new letters decode in
                    m_glitch.Pulse(0.25f, 0.6f);
                    break;
                case KeyKind.Ok:
                    if (m_text.Trim().Length == 0)
                    {
                        Refuse();
                        return;
                    }
                    Finish(true);
                    return;
                case KeyKind.Cancel:
                    Finish(false);
                    return;
            }
        }

        /// <summary>Nothing to save or no room left: a short shake and a hard glitch instead.</summary>
        private void Refuse()
        {
            m_shakeUntil = Time.time + 0.25f;
            m_glitch.Pulse(0.2f, 0.7f);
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
            m_group.interactable = false;
            m_group.blocksRaycasts = false;
            m_canvas = (RectTransform)go.transform;
            m_canvas.sizeDelta = new Vector2(Width, Height);
            m_canvas.localScale = Vector3.one * Scale;

            // Everything that shakes and tears lives in the content; the fingertip cursors and the beam stay on top
            m_content = NvStyle.Rect("Content", m_canvas);
            m_content.sizeDelta = new Vector2(Width, Height);

            var glass = NvStyle.ChamferImage("Glass", m_content, 26f, NvStyle.WithAlpha(NvStyle.Background, 0.9f));
            NvStyle.Stretch(glass.rectTransform);
            NvStyle.ScanlineOverlay(m_content, 4f, Height);
            m_outline = NvStyle.ChamferImage("Outline", m_content, 26f, NvStyle.Accent, false, 3f);
            NvStyle.Stretch(m_outline.rectTransform);

            // Header: blinking lamp, "// INPUT" tag, the title, a character counter, a rule under it
            m_lamp = NvStyle.Solid("Lamp", m_content, NvStyle.Accent);
            NvStyle.Place(m_lamp.rectTransform, 40f, 22f, 10f, 18f);
            m_tag = NvStyle.Label("Tag", m_content, 20, NvStyle.Accent);
            NvStyle.Place(m_tag.rectTransform, 60f, 16f, 140f, 30f);
            m_tag.text = "// INPUT";
            m_title = NvStyle.Label("Title", m_content, 20, NvStyle.Muted);
            NvStyle.Place(m_title.rectTransform, 200f, 16f, Width - 360f, 30f);
            m_counter = NvStyle.Label("Counter", m_content, 20, NvStyle.Muted, TextAnchor.MiddleRight);
            NvStyle.Place(m_counter.rectTransform, Width - 160f, 16f, 120f, 30f);
            var rule = NvStyle.Solid("Rule", m_content, NvStyle.Dim);
            NvStyle.Place(rule.rectTransform, 40f, 50f, Width - 80f, 2f);

            // Text field in brackets, with a blinking block caret
            var field = NvStyle.Rect("FieldBox", m_content);
            NvStyle.Place(field, 40f, 60f, Width - 80f, 64f);
            m_fieldBrackets = NvStyle.Brackets("Brackets", field, NvStyle.Accent, 0.12f, 3f);
            NvStyle.Stretch(m_fieldBrackets.rectTransform);
            m_field = NvStyle.Label("Field", m_content, 40, NvStyle.Text);
            NvStyle.Place(m_field.rectTransform, 60f, 64f, Width - 120f, 56f);
            m_caret = NvStyle.Solid("Caret", m_content, NvStyle.Accent);
            m_caret.rectTransform.anchorMin = m_caret.rectTransform.anchorMax = new Vector2(0f, 1f);
            m_caret.rectTransform.pivot = new Vector2(0f, 0.5f);
            m_caret.rectTransform.sizeDelta = new Vector2(16f, 36f);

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
            Relabel();

            m_glitch = go.AddComponent<NvGlitch>();
            m_glitch.Init(m_content, new Vector2(Width, Height), m_canvas);

            for (var i = 0; i < 2; i++)
            {
                var cursor = NvStyle.ChamferImage("Cursor", m_canvas, 6f, NvStyle.Accent, false, 2f);
                cursor.rectTransform.anchorMin = cursor.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                cursor.enabled = false;
                m_cursors[i] = cursor;
            }

            // The bright line the picture opens from and collapses into
            m_beam = NvStyle.Solid("Beam", m_canvas, Color.white);
            m_beam.rectTransform.anchorMin = m_beam.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            m_beam.rectTransform.sizeDelta = new Vector2(Width * 1.04f, 5f);
            m_beam.enabled = false;
            go.SetActive(false);
        }

        private Key AddKey(KeyKind kind, string label, float x, float y, float width)
        {
            var rect = NvStyle.Rect("Key", m_content);
            NvStyle.Place(rect, x, y, width, KeyHeight);
            var face = NvStyle.Rect("Face", rect);
            NvStyle.Stretch(face);
            var fill = NvStyle.ChamferImage("Fill", face, 9f, NvStyle.Panel);
            NvStyle.Stretch(fill.rectTransform);
            var outline = NvStyle.ChamferImage("Outline", face, 9f, NvStyle.Dim, false, 2f);
            NvStyle.Stretch(outline.rectTransform);
            var text = NvStyle.Label("Label", face, kind == KeyKind.Char ? 30 : 22, NvStyle.Text, TextAnchor.MiddleCenter);
            NvStyle.Stretch(text.rectTransform);
            var key = new Key { Kind = kind, Text = label, Rect = rect, Face = face, Fill = fill, Outline = outline, Label = text };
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
                    key.Text = s_layoutNames[m_layout];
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
                key.Text = row[key.Column].ToString();
                var width = key.Rect.sizeDelta.x;
                var rowWidth = row.Length * width + (row.Length - 1) * KeyGap;
                var x = (Width - rowWidth) * 0.5f + key.Column * (width + KeyGap);
                NvStyle.Place(key.Rect, x, RowsTop + key.Row * (KeyHeight + KeyGap), width, KeyHeight);
            }
        }
    }
}
