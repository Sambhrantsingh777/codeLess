using System;
using Avalonia.Threading;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Drops the text input that may follow a key press we already handled (macOS Option symbols such as ⌥Z = "Ω",
    /// Alt-as-Meta / Ctrl combos in the terminal). The suppression is scoped to that one keystroke: it expires as soon
    /// as the dispatcher goes idle after the key (and after <see cref="MaxAgeMs"/> as a backstop).
    ///
    /// It must not wait for "the next key down" to clear itself: on macOS, while an input-method client is attached
    /// (editor, terminal), Avalonia sends plain letters straight to the input context, which inserts them as text with
    /// no KeyDown at all. A flag that stayed armed after a handled ⌥/Ctrl shortcut (which produces no text either)
    /// therefore swallowed the next letter the user typed.
    /// </summary>
    public sealed class TextInputSuppression
    {
        public const int MaxAgeMs = 500;
        private long armedAtMs = -1;
        private int generation;

        public bool IsArmed => armedAtMs >= 0 && Environment.TickCount64 - armedAtMs <= MaxAgeMs;

        /// <summary>Swallow the next text input if it belongs to the keystroke being handled right now.</summary>
        public void Arm()
        {
            armedAtMs = Environment.TickCount64;
            int gen = ++generation;
            // Text produced by the same keystroke is raised while the key is still being dispatched; once the
            // dispatcher reaches background work, anything after that is a new keystroke.
            Dispatcher.UIThread.Post(() => { if (gen == generation) armedAtMs = -1; }, DispatcherPriority.Background);
        }

        public void Clear()
        {
            armedAtMs = -1;
            generation++;
        }

        /// <summary>True (and disarmed) when this text input should be dropped.</summary>
        public bool TryConsume()
        {
            bool drop = IsArmed;
            Clear();
            return drop;
        }
    }
}
