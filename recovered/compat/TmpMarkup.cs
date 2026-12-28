using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Signalis
{
    // Resolve markup once during tag stripping, indexed by the same character
    // positions as TMP visibility. Line wrapping and missing glyphs keep those indices.
    public sealed class TmpMarkup
    {
        readonly Stack<Color32> saved = new Stack<Color32>();
        readonly Color32[] colors;
        readonly byte opacity;
        readonly float em;
        float[] cells;
        float cell;
        Dictionary<int, float> percentPositions;
        Color32 current;
        int filled;

        public TmpMarkup(int length, Color32 initial, float scaledTabWidth, int tabSize)
        {
            colors = new Color32[length];
            current = initial;
            opacity = initial.a;
            em = tabSize > 0 ? scaledTabWidth / tabSize : 0f;
        }

        public float CellAt(int index)
        {
            return index < filled && cells != null ? cells[index] : cell;
        }

        public Color32 ColorAt(int index)
        {
            return index < filled ? colors[index] : current;
        }

        // A percentage position sets the pen for the following character only.
        // Keep its stripped index so wrapping can revisit the same character.
        public bool TryPosition(int index, float width, out float position)
        {
            float percent;
            if (percentPositions != null && percentPositions.TryGetValue(index, out percent))
            {
                position = width * percent / 100f;
                return true;
            }
            position = 0f;
            return false;
        }

        // Return the TMP simple hash for a named style. The firstpass bridge
        // looks up its opening definition in the game's own style sheet.
        public int Tag(string source, int start, int end, int count)
        {
            while (filled < count)
            {
                if (cells != null) cells[filled] = cell;
                colors[filled++] = current;
            }
            string tag = source.Substring(start, end - start);
            if (tag.Equals("/color", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("/style", StringComparison.OrdinalIgnoreCase))
            {
                if (saved.Count != 0) current = saved.Pop();
            }
            else if (tag.StartsWith("pos=", StringComparison.OrdinalIgnoreCase) && tag[tag.Length - 1] == '%')
            {
                float percent;
                if (float.TryParse(tag.Substring(4, tag.Length - 5),
                                   NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                                   CultureInfo.InvariantCulture, out percent) &&
                    !float.IsInfinity(percent) && !float.IsNaN(percent))
                {
                    if (percentPositions == null) percentPositions = new Dictionary<int, float>();
                    percentPositions[count] = percent;
                }
            }
            else if (tag.Equals("/mspace", StringComparison.OrdinalIgnoreCase))
            {
                cell = 0f;
            }
            else if (tag.StartsWith("mspace=", StringComparison.OrdinalIgnoreCase))
            {
                bool relative = tag.EndsWith("em", StringComparison.OrdinalIgnoreCase);
                int suffix = relative || tag.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
                float value;
                if (float.TryParse(tag.Substring(7, tag.Length - 7 - suffix), NumberStyles.AllowDecimalPoint,
                                   CultureInfo.InvariantCulture, out value) && value >= 0f && !float.IsInfinity(value))
                {
                    if (cells == null) cells = new float[colors.Length];
                    cell = relative ? value * em : value;
                }
            }
            else if (tag.StartsWith("style=", StringComparison.OrdinalIgnoreCase))
            {
                saved.Push(current);
                int hash = 0;
                for (int i = 6; i < tag.Length; ++i)
                    if (tag[i] != '"') hash = unchecked(hash * 33 ^ tag[i]);
                return hash;
            }
            else if (tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase) ||
                     (tag.Length > 0 && tag[0] == '#'))
            {
                saved.Push(current);
                ApplyColor(tag);
            }
            return 0;
        }

        public void Style(string definition)
        {
            if (definition == null) return;
            int start = 0;
            while ((start = definition.IndexOf('<', start)) >= 0)
            {
                int end = definition.IndexOf('>', ++start);
                if (end < 0) return;
                ApplyColor(definition.Substring(start, end - start));
                start = end + 1;
            }
        }

        void ApplyColor(string tag)
        {
            if (tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(6);
            if (tag.Equals("red", StringComparison.OrdinalIgnoreCase))
            {
                current = new Color32(255, 0, 0, opacity);
                return;
            }
            if ((tag.Length != 7 && tag.Length != 9) || tag[0] != '#') return;
            uint rgba = 0;
            for (int i = 1; i < tag.Length; ++i)
            {
                int digit = tag[i];
                if (digit >= '0' && digit <= '9') digit -= '0';
                else if (digit >= 'a' && digit <= 'f') digit -= 'a' - 10;
                else if (digit >= 'A' && digit <= 'F') digit -= 'A' - 10;
                else return;
                rgba = (rgba << 4) | (uint)digit;
            }
            if (tag.Length == 7) rgba = (rgba << 8) | 255;
            byte alpha = (byte)rgba;
            current = new Color32((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8),
                                  alpha < opacity ? alpha : opacity);
        }

        // Tab positions are relative to the line origin, even for centered labels.
        public static float NextTab(float position, float width)
        {
            return width > 0f ? ((int)(position / width) + 1) * width : position;
        }
    }
}
