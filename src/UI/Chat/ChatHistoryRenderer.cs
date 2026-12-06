using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// Uses native NGUI layout for both text and its sender-only mask. Only visible
    /// sender quads get eight outline copies; timestamps and bodies never do.
    /// </summary>
    internal sealed class ChatHistoryRenderer
    {
        internal const float OutlineDistancePixels = 2f;
        private readonly UILabel label;
        private readonly UILabel mask;
        private readonly float clipBottom;
        private readonly float clipTop;
        private bool hasOutlines;
        private readonly List<Vector3> maskVertices = new List<Vector3>();
        private readonly List<Vector2> maskUvs = new List<Vector2>();
        private readonly List<Color> maskColors = new List<Color>();
        private readonly List<Vector3> outlineVertices = new List<Vector3>();
        private readonly List<Vector2> outlineUvs = new List<Vector2>();
        private readonly List<Color> outlineColors = new List<Color>();

        public ChatHistoryRenderer(UILabel label, UILabel mask, float clipBottom, float clipTop)
        {
            this.label = label;
            this.mask = mask;
            this.clipBottom = clipBottom;
            this.clipTop = clipTop;
            // The companion supplies geometry only; it must never submit its own
            // draw call. Both labels belong to the same clip panel for native alpha.
            mask.enabled = false;
            label.effectStyle = UILabel.Effect.None;
            label.onPostFill += AddSenderOutlines;
        }

        public void SetEntries(IReadOnlyList<ChatHistoryEntry> entries)
        {
            var text = new StringBuilder();
            var hidden = new StringBuilder();
            hasOutlines = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (i != 0) { text.Append('\n'); hidden.Append('\n'); }
                text.Append(entries[i].Text);
                hidden.Append(entries[i].OutlineMask);
                hasOutlines |= entries[i].HasOutline;
            }
            label.text = text.ToString();
            mask.text = hidden.ToString();
            label.ProcessText();
            label.MarkAsChanged();
        }

        private void AddSenderOutlines(
            UIWidget widget, int start, List<Vector3> vertices, List<Vector2> uvs, List<Color> colors)
        {
            if (!hasOutlines || vertices.Count == start ||
                (label.bitmapFont != null && label.bitmapFont.packedFontShader))
                return; // Native packed-channel fonts do not support NGUI effects.

            maskVertices.Clear(); maskUvs.Clear(); maskColors.Clear();
            outlineVertices.Clear(); outlineUvs.Clear(); outlineColors.Clear();
            try
            {
                mask.ambigiousFont = label.ambigiousFont;
                mask.fontSize = label.fontSize;
                mask.fontStyle = label.fontStyle;
                mask.spacingX = label.spacingX;
                mask.spacingY = label.spacingY;
                mask.alignment = label.alignment;
                mask.pivot = label.pivot;
                mask.overflowMethod = label.overflowMethod;
                mask.width = label.width;
                mask.height = label.height;
                mask.maxLineCount = label.maxLineCount;
                mask.multiLine = label.multiLine;
                mask.symbolStyle = label.symbolStyle;
                mask.supportEncoding = label.supportEncoding;
                mask.color = label.color;
                mask.effectStyle = UILabel.Effect.None;
                mask.applyGradient = false;
                mask.ProcessText();
                // A disabled widget does not run UpdateGeometry. Refresh its parent
                // alpha explicitly so fade/reveal cannot reuse the previous frame.
                mask.CalculateFinalAlpha(Time.frameCount);
                mask.OnFill(maskVertices, maskUvs, maskColors);
            }
            finally
            {
                // UILabel's dynamic-font setter registers font usage even while
                // disabled. OnDisable already ran, so release it here rather
                // than depending on another disable callback at destruction.
                mask.trueTypeFont = null;
            }

            // NGUI emits quads (including each bold copy). Keep native UVs and
            // colours, including panel opacity and premultiplied-alpha handling.
            for (int i = 0; i + 3 < maskVertices.Count; i += 4)
            {
                if (maskColors[i].a <= 0f)
                    continue;
                float bottom = maskVertices[i].y, top = bottom;
                for (int j = 1; j < 4; j++)
                {
                    bottom = Mathf.Min(bottom, maskVertices[i + j].y);
                    top = Mathf.Max(top, maskVertices[i + j].y);
                }
                if (top + OutlineDistancePixels < clipBottom ||
                    bottom - OutlineDistancePixels > clipTop)
                    continue;

                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                    {
                        if (x == 0 && y == 0) continue;
                        for (int j = 0; j < 4; j++)
                        {
                            Vector3 vertex = maskVertices[i + j];
                            vertex.x += x * OutlineDistancePixels;
                            vertex.y += y * OutlineDistancePixels;
                            outlineVertices.Add(vertex);
                            outlineUvs.Add(maskUvs[i + j]);
                            outlineColors.Add(maskColors[i + j]);
                        }
                    }
            }

            // Effects must precede this label's foreground, not cover its letters
            // or change vertices already belonging to another widget in the batch.
            vertices.InsertRange(start, outlineVertices);
            uvs.InsertRange(start, outlineUvs);
            colors.InsertRange(start, outlineColors);
        }
    }
}
