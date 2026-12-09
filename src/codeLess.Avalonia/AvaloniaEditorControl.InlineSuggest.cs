using System;
using Avalonia.Threading;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Inline suggestions (ghost text, VS Code "inline completions") for the Avalonia editor: every edit asks the shared
    /// <see cref="InlineCompletionService"/> (cache, type-through, skip rules, Rymiq AI WebSocket / BYOK providers) for a
    /// suggestion; instant results show at once, async ones arrive on a worker thread and are marshalled with UiPost and
    /// re-validated against the caret. Caret jumps, selections, Esc, buffer switches and focus loss hide the ghost.
    /// Nothing here runs per KeyDown (macOS IME: plain letters arrive as TextInput only), only per buffer edit / caret move.
    /// Rendering lives in AvaloniaEditorCanvas.InlineSuggest.cs; Tab / Ctrl+Right / Esc in the canvas key handler.
    /// </summary>
    public partial class AvaloniaEditorControl
    {
        private InlineCompletionService inlineCompletions;
        private UiPost inlineUi;
        private bool inlineFocusHooked;

        /// <summary>The window's shared inline completion service (null = inline suggestions off for this editor).</summary>
        public InlineCompletionService InlineCompletions
        {
            get => inlineCompletions;
            set
            {
                inlineCompletions = value;
                inlineUi = UiPost.CaptureCurrent();
                HookInlineFocus();
            }
        }

        private Func<InlineCompletionService> inlineFactory;

        /// <summary>
        /// Creates the service on the first edit that could use it (keeps the AI engine lazy until someone types).
        /// Returning null leaves suggestions off for now; the factory is asked again on the next edit.
        /// </summary>
        public Func<InlineCompletionService> InlineCompletionsFactory
        {
            get => inlineFactory;
            set { inlineFactory = value; if (inlineUi == null) inlineUi = UiPost.CaptureCurrent(); HookInlineFocus(); }
        }

        private void HookInlineFocus()
        {
            if (!inlineFocusHooked && Canvas != null)
            {
                inlineFocusHooked = true;
                Canvas.LostFocus += (s, e) => HideInlineSuggestion();
            }
        }

        private InlineCompletionService ResolveInlineCompletions()
        {
            if (inlineCompletions == null && inlineFactory != null)
            {
                try { inlineCompletions = inlineFactory(); } catch { inlineCompletions = null; }
            }
            return inlineCompletions;
        }

        /// <summary>Raised when the ghost appears or disappears (context key inlineSuggestionVisible, status).</summary>
        public event Action<bool> InlineSuggestionVisibilityChanged;

        /// <summary>True while a ghost suggestion is shown at the caret.</summary>
        public bool IsInlineSuggestionVisible => CurrentBuffer != null && !string.IsNullOrEmpty(CurrentBuffer.GhostText);

        /// <summary>Text of the visible suggestion ("" when none). Test hook.</summary>
        public string InlineSuggestionText => CurrentBuffer?.GhostText ?? "";

        private bool lastInlineVisible;

        private void RaiseInlineVisibility()
        {
            bool v = IsInlineSuggestionVisible;
            if (v == lastInlineVisible) return;
            lastInlineVisible = v;
            InlineSuggestionVisibilityChanged?.Invoke(v);
        }

        /// <summary>After every edit (typing, paste, accept): request a suggestion (instant type-through / cache, else debounced).</summary>
        private void OnInlineBufferModified()
        {
            var buf = CurrentBuffer;
            if (buf == null || (inlineCompletions == null && inlineFactory == null)) return;
            var svc = ResolveInlineCompletions();
            if (svc == null) return;
            RequestInlineSuggestionCore(svc, buf);
        }

        /// <summary>Caret moved: an edit keeps the ghost (the request above re-anchored it); a jump / selection hides it.</summary>
        private void OnInlineCaretMoved()
        {
            var buf = CurrentBuffer;
            if (buf == null || inlineCompletions == null) return;
            if (InlineSuggestionRules.CaretLeftAnchor(buf))
            {
                HideInlineSuggestion();
            }
            else if (string.IsNullOrEmpty(buf.GhostText) && (buf.HasSelection() || buf.HasMultiCursors))
            {
                inlineCompletions.Cancel();
            }
        }

        private void RequestInlineSuggestionCore(InlineCompletionService svc, EditorTabBuffer buf)
        {
            InlineSuggestionRules.Clear(buf);
            var ui = inlineUi ?? UiPost.CaptureCurrent();
            InlineCompletionResult instant = null;
            try
            {
                instant = svc.RequestCompletion(buf, r => ui.Post(() => ApplyInlineResult(r), DispatcherPriority.Input));
            }
            catch { }
            if (instant != null) ApplyInlineResult(instant);
            else { Canvas?.InvalidateVisual(); RaiseInlineVisibility(); }
        }

        private void ApplyInlineResult(InlineCompletionResult r)
        {
            var svc = inlineCompletions;
            var buf = CurrentBuffer;
            if (svc == null || buf == null) return;
            if (InlineSuggestionRules.TryApply(r, buf, svc))
            {
                Canvas?.InvalidateVisual();
            }
            RaiseInlineVisibility();
        }

        /// <summary>
        /// editor.action.inlineSuggest.trigger (Alt+\ / ⌥\): asks now, bypassing the debounce and a provider-error pause.
        /// Returns the skip reason when no request could be made ("" when one was made or a suggestion is shown).
        /// </summary>
        public string TriggerInlineSuggestion()
        {
            var svc = ResolveInlineCompletions();
            var buf = CurrentBuffer;
            if (svc == null) return "inline suggestions are not available in this editor";
            if (buf == null) return "no editor";
            svc.ResetCooldown();
            int prev = svc.DebounceMsOverride;
            svc.DebounceMsOverride = 0;
            svc.ExplicitInvoke = true; // intent "invoked": the server may answer with a longer block
            try { RequestInlineSuggestionCore(svc, buf); }
            finally { svc.DebounceMsOverride = prev; svc.ExplicitInvoke = false; }
            return IsInlineSuggestionVisible ? "" : (svc.LastSkipReason ?? "");
        }

        /// <summary>editor.action.inlineSuggest.hide / Esc / focus loss / buffer switch: hides and cancels.</summary>
        public void HideInlineSuggestion()
        {
            inlineCompletions?.Cancel();
            if (InlineSuggestionRules.Clear(CurrentBuffer)) Canvas?.InvalidateVisual();
            RaiseInlineVisibility();
        }

        /// <summary>Called by the canvas after Esc dismissed the ghost (forgets it so typing does not resurrect it).</summary>
        internal void OnInlineSuggestionDismissedByKey()
        {
            inlineCompletions?.Cancel();
            if (CurrentBuffer != null) { CurrentBuffer.GhostLine = -1; CurrentBuffer.GhostCol = -1; }
            RaiseInlineVisibility();
        }

        /// <summary>The editor shows another buffer: the previous one's ghost and pending request are dropped.</summary>
        private void OnInlineBufferSwitch(EditorTabBuffer previous, EditorTabBuffer next)
        {
            if (ReferenceEquals(previous, next)) return;
            inlineCompletions?.Cancel();
            InlineSuggestionRules.Clear(previous);
            InlineSuggestionRules.Clear(next);
            RaiseInlineVisibility();
        }
    }
}
