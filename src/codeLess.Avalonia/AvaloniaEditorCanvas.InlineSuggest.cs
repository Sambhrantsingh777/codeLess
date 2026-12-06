using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Ghost text rendering, styled like VS Code's inline suggestions: italic, editorGhostText foreground
    /// (<see cref="UiTokens.EditorGhostTextForeground"/>), drawn right at the caret. Text after the caret moves behind the
    /// suggestion (single-line) or after its last line (multi-line); extra lines are painted as rows below the caret line
    /// (gutter left blank, like VS Code's view zone) in a deferred overlay so later rows never draw over them.
    /// No "[Tab to accept]" label.
    /// </summary>
    public partial class AvaloniaVirtualEditorCanvas
    {
        /// <summary>Lines of the ghost painted on the last frame (1 = single-line). Test / diagnostics hook.</summary>
        public int LastFrameGhostLineCount { get; private set; }

        private static string ExpandGhostTabs(string s, int tab, int startVcol)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\t') < 0) return s ?? "";
            int t = Math.Max(1, tab);
            var sb = new StringBuilder(s.Length + 8);
            int v = startVcol;
            foreach (char c in s)
            {
                if (c == '\t')
                {
                    int n = t - (v % t);
                    sb.Append(' ', n);
                    v += n;
                }
                else { sb.Append(c); v++; }
            }
            return sb.ToString();
        }

        private void DrawInlineSuggestion(DrawingContext context, EditorTabBuffer buf, EditorVisualRow vr, string lineText, double y,
            double codeBaseX, double codeAreaRight, Typeface fontRegular, Typeface fontItalic, Color bg, Color lineHighlight, Color gutterBg,
            List<EditorVisualRow> rows, int rowIndex, double rowOffsetPx, Color textPrimary)
        {
            string ghost = (buf.GhostTextSuggestion ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            if (ghost.Length == 0) return;
            string[] lines = ghost.Split('\n');
            LastFrameGhostLineCount = lines.Length;
            int tab = TabFor(buf);
            var ghostBrush = AvaloniaColorHelper.ToBrush(UiTokens.EditorGhostTextForeground(Theme));
            int col = Math.Max(0, Math.Min(lineText.Length, buf.CursorCol));
            double gx = RowColX(buf, vr, col, codeBaseX);
            int caretVcol = EditorTextLayout.VisualColumn(lineText, col, tab);

            int rowEnd = vr.IsLastRow ? lineText.Length : Math.Min(lineText.Length, vr.End);
            string suffix = col < rowEnd ? lineText.Substring(col, rowEnd - col) : "";
            var suffixBrush = new SolidColorBrush(textPrimary);

            string first = ExpandGhostTabs(lines[0], tab, caretVcol);
            if (suffix.Length > 0 && gx < codeAreaRight)
            {
                // the rest of the line moves behind the suggestion: hide it where it is drawn now
                var cover = new Rect(gx, y, Math.Max(0, codeAreaRight - gx), LineHeight);
                context.FillRectangle(new SolidColorBrush(bg), cover);
                context.FillRectangle(new SolidColorBrush(lineHighlight), cover);
            }
            var gft = new FormattedText(first, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, fontItalic, FontSizePx, ghostBrush);
            double ty = y + (LineHeight - gft.Height) / 2.0;
            if (first.Length > 0) context.DrawText(gft, new Point(gx, ty));
            if (lines.Length == 1)
            {
                if (suffix.Length > 0)
                {
                    string s = ExpandGhostTabs(suffix, tab, caretVcol + first.Length);
                    var sft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, fontRegular, FontSizePx, suffixBrush);
                    context.DrawText(sft, new Point(gx + first.Length * CharWidth, ty));
                }
                return;
            }

            // Multi-line suggestion: the following lines appear as rows under the caret line.
            double top = y;
            double height = Bounds.Height;
            double rightEdge = codeAreaRight;
            int gutterW = (int)GutterWidth;
            string tail = suffix;
            deferredOverlays.Add(() =>
            {
                using (context.PushClip(new Rect(0, 0, Math.Max(0, rightEdge), Math.Max(0, height))))
                {
                    var bgBrush = new SolidColorBrush(bg);
                    var gutBrush = new SolidColorBrush(gutterBg);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        double ly = top + i * LineHeight;
                        if (ly > height) break;
                        context.FillRectangle(gutBrush, new Rect(0, ly, gutterW, LineHeight));
                        context.FillRectangle(bgBrush, new Rect(gutterW + 1, ly, Math.Max(0, rightEdge - gutterW - 1), LineHeight));
                        string t = ExpandGhostTabs(lines[i], tab, 0);
                        var lft = new FormattedText(t, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, fontItalic, FontSizePx, ghostBrush);
                        double lty = ly + (LineHeight - lft.Height) / 2.0;
                        if (t.Length > 0) context.DrawText(lft, new Point(codeBaseX, lty));
                        if (i == lines.Length - 1 && tail.Length > 0)
                        {
                            string s = ExpandGhostTabs(tail, tab, t.Length);
                            var sft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, fontRegular, FontSizePx, suffixBrush);
                            context.DrawText(sft, new Point(codeBaseX + t.Length * CharWidth, lty));
                        }
                    }
                }
            });
        }
    }
}
