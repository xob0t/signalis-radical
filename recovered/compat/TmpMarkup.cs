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
        readonly Stack<string> savedFonts = new Stack<string>();
        readonly Color32[] colors;
        readonly Color32 initialColor;
        readonly byte opacity;
        readonly float em;
        byte[] alignments;
        byte alignment;
        float[] cells;
        float cell;
        string[] fonts;
        string currentFont;
        Dictionary<int, float> percentPositions;
        Color32 current;
        int filled;

        public TmpMarkup(int length, Color32 initial, float scaledTabWidth, int tabSize)
        {
            colors = new Color32[length];
            current = initialColor = initial;
            opacity = initial.a;
            em = tabSize > 0 ? scaledTabWidth / tabSize : 0f;
        }

        // Preserve a hard page break as one control character. Markup stays
        // indexed against the full document, including across page boundaries.
        public static string PageBreaks(string source)
        {
            const string marker = "<page>";
            int at = source.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return source;
            var text = new System.Text.StringBuilder(source.Length);
            int start = 0;
            do
            {
                text.Append(source, start, at - start);
                text.Append('\f');
                start = at + marker.Length;
                at = source.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase);
            } while (at >= 0);
            return text.Append(source, start, source.Length - start).ToString();
        }

        // Measure once with the existing wrap and glyph rules. A hard break
        // creates a page even for the blank cover. A soft break needs content
        // after it, so terminal newlines never create a spurious last page.
        public static int SelectPage(int[] chars, int[] starts, int[] ends, float[] widths, bool[] drawable,
                                     int requested, float height, float advance, int maxChars, int maxLines,
                                     ref int count, ref int lines, out int quads)
        {
            if (lines == 0)
            {
                count = quads = 0;
                return 1;
            }
            int capacity = advance > 0f && height > 0f ? Math.Max(1, (int)(height / advance)) : lines;
            int pages = 0, first = 0, last = 0;
            if (requested < 1) requested = 1;
            for (int start = 0; start < lines; )
            {
                int end = start + 1;
                while (end < lines && chars[ends[end - 1]] != '\f') ++end;
                int occupied = end;
                while (occupied > start + 1)
                {
                    int line = occupied - 1, i = starts[line];
                    while (i < ends[line] && IsInvisibleGlyph(chars[i])) ++i;
                    if (i < ends[line]) break;
                    --occupied;
                }
                int parts = 1 + (occupied - start - 1) / capacity;
                if (pages < requested)
                {
                    // Clamp out-of-range requests to the last page.
                    int part = Math.Min(parts, requested - pages) - 1;
                    first = start + part * capacity;
                    last = part + 1 == parts ? end : first + capacity;
                }
                pages += parts;
                start = end;
            }

            int offset = starts[first];
            int stop = last < lines && chars[ends[last - 1]] != '\f' ? starts[last] : ends[last - 1];
            count = stop - offset;
            lines = count == 0 ? 0 : last - first;
            quads = 0;
            for (int i = 0; i < lines; ++i)
            {
                starts[i] = starts[first + i];
                ends[i] = ends[first + i];
                widths[i] = widths[first + i];
                if (i >= maxLines) continue;
                for (int j = starts[i]; j < ends[i] && j - offset < maxChars; ++j)
                    if (drawable[j]) ++quads;
            }
            return pages;
        }

        public int AlignmentAt(int start, int fallback)
        {
            int value = start < filled && alignments != null ? alignments[start] : alignment;
            return value == 0 ? fallback : value;
        }

        // A page arrow or numeric comparison such as <2nm is literal text.
        public static bool IsTagStart(string text, int index)
        {
            if (index + 1 >= text.Length) return false;
            char next = text[index + 1];
            return next == '/' || next == '#' || (next >= 'a' && next <= 'z') || (next >= 'A' && next <= 'Z');
        }

        public float CellAt(int index)
        {
            return index < filled && cells != null ? cells[index] : cell;
        }

        public Color32 ColorAt(int index)
        {
            return index < filled ? colors[index] : current;
        }

        public string FontAt(int index)
        {
            return index < filled && fonts != null ? fonts[index] : currentFont;
        }

        // Space, control characters, non-breaking space and zero-width markers
        // advance the pen when present in a font dictionary without emitting a quad.
        public static bool IsInvisibleGlyph(int ch)
        {
            return ch <= 32 || ch == 160 || ch == 8203 || ch == 8288;
        }

        // Kana and Han ideographs wrap at character boundaries rather than rewinding
        // across an entire phrase to an earlier space. Korean Hangul keeps word breaks.
        public static bool IsCjkBreak(int ch)
        {
            return (ch >= 0x3040 && ch <= 0x30FF) ||
                   (ch >= 0x3400 && ch <= 0x9FFF) ||
                   (ch >= 0xF900 && ch <= 0xFAFF);
        }

        // Group emitted quads into compact non-empty submeshes ordered with the
        // primary font first (when present) and additional fonts by first use.
        public static int BuildSubmeshTriangles(object[] quadFonts, int quadCount, object primaryFont,
                                                out object[] usedFonts, out int[][] subTris)
        {
            if (quadCount <= 0)
            {
                usedFonts = new object[0];
                subTris = new int[0][];
                return 0;
            }

            bool allPrimary = true;
            for (int q = 0; q < quadCount; ++q)
            {
                if (!ReferenceEquals(quadFonts[q], primaryFont))
                {
                    allPrimary = false;
                    break;
                }
            }
            if (allPrimary)
            {
                int[] tris = new int[quadCount * 6];
                for (int q = 0; q < quadCount; ++q)
                {
                    int vi = q * 4, ti = q * 6;
                    tris[ti] = vi;
                    tris[ti + 1] = vi + 1;
                    tris[ti + 2] = vi + 2;
                    tris[ti + 3] = vi + 2;
                    tris[ti + 4] = vi + 3;
                    tris[ti + 5] = vi;
                }
                usedFonts = new object[] { primaryFont };
                subTris = new int[][] { tris };
                return 1;
            }

            var fontsList = new List<object>(4);
            var countsList = new List<int>(4);
            bool hasPrimary = false;
            for (int q = 0; q < quadCount; ++q)
            {
                if (ReferenceEquals(quadFonts[q], primaryFont))
                {
                    hasPrimary = true;
                    break;
                }
            }
            if (hasPrimary)
            {
                fontsList.Add(primaryFont);
                countsList.Add(0);
            }
            int[] quadSlots = new int[quadCount];
            for (int q = 0; q < quadCount; ++q)
            {
                object f = quadFonts[q];
                int slot = -1;
                for (int s = 0; s < fontsList.Count; ++s)
                {
                    if (ReferenceEquals(fontsList[s], f))
                    {
                        slot = s;
                        break;
                    }
                }
                if (slot < 0)
                {
                    slot = fontsList.Count;
                    fontsList.Add(f);
                    countsList.Add(0);
                }
                quadSlots[q] = slot;
                countsList[slot] = countsList[slot] + 1;
            }

            int subCount = fontsList.Count;
            usedFonts = fontsList.ToArray();
            subTris = new int[subCount][];
            int[] writePos = new int[subCount];
            for (int s = 0; s < subCount; ++s)
                subTris[s] = new int[countsList[s] * 6];
            for (int q = 0; q < quadCount; ++q)
            {
                int slot = quadSlots[q];
                int[] dst = subTris[slot];
                int vi = q * 4, ti = writePos[slot];
                dst[ti] = vi;
                dst[ti + 1] = vi + 1;
                dst[ti + 2] = vi + 2;
                dst[ti + 3] = vi + 2;
                dst[ti + 4] = vi + 3;
                dst[ti + 5] = vi;
                writePos[slot] = ti + 6;
            }
            return subCount;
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
                if (alignments != null) alignments[filled] = alignment;
                if (fonts != null) fonts[filled] = currentFont;
                colors[filled++] = current;
            }
            string tag = source.Substring(start, end - start);
            if (tag.StartsWith("align=", StringComparison.OrdinalIgnoreCase))
            {
                if (alignments == null) alignments = new byte[colors.Length];
                if (tag.Equals("align=center", StringComparison.OrdinalIgnoreCase)) alignment = 2;
                else if (tag.Equals("align=right", StringComparison.OrdinalIgnoreCase)) alignment = 4;
                else if (tag.Equals("align=left", StringComparison.OrdinalIgnoreCase)) alignment = 1;
            }
            else if (tag.Equals("/align", StringComparison.OrdinalIgnoreCase)) alignment = 0;
            else if (tag.Equals("/color", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("/style", StringComparison.OrdinalIgnoreCase))
            {
                current = saved.Count != 0 ? saved.Pop() : initialColor;
            }
            else if (tag.Length == 9 && tag.StartsWith("alpha=#", StringComparison.OrdinalIgnoreCase))
            {
                byte alpha;
                if (byte.TryParse(tag.Substring(7), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out alpha))
                {
                    // Alpha modifies the current color without nesting another
                    // color scope. Cover footers repeat alpha before resetting it.
                    current.a = alpha < opacity ? alpha : opacity;
                }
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
            else if (tag.Equals("/font", StringComparison.OrdinalIgnoreCase))
            {
                currentFont = savedFonts.Count != 0 ? savedFonts.Pop() : null;
            }
            else if (tag.StartsWith("font=", StringComparison.OrdinalIgnoreCase))
            {
                string name = tag.Substring(5).Trim();
                if (name.Length > 0)
                {
                    char first = name[0];
                    char last = name[name.Length - 1];
                    bool startsQuote = first == '"' || first == '\'';
                    bool endsQuote = last == '"' || last == '\'';
                    if (startsQuote || endsQuote)
                    {
                        if (name.Length < 2 || first != last)
                            name = string.Empty;
                        else
                            name = name.Substring(1, name.Length - 2).Trim();
                    }
                    if (name.Length > 0)
                    {
                        savedFonts.Push(currentFont);
                        if (name.Equals("default", StringComparison.OrdinalIgnoreCase))
                        {
                            currentFont = null;
                        }
                        else
                        {
                            if (fonts == null) fonts = new string[colors.Length];
                            currentFont = name;
                        }
                    }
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
