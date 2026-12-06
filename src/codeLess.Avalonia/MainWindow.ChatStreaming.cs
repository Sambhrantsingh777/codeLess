using System;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using codeLess.Studio;

namespace codeLess.AvaloniaApp
{
    /// <summary>
    /// Chat streaming: while a turn runs, the engine's <see cref="LlmHarnessAndAgentEngine.OnStreamingChunk"/> deltas
    /// (worker thread) are accumulated and shown in a streaming card, marshalled with UiPost and throttled to ~30 fps.
    /// The handler is removed when the turn ends (finally); the finished reply then replaces the streaming card.
    /// </summary>
    public partial class MainWindow
    {
        private const int ChatStreamFrameMs = 33;

        /// <summary>Tests: await the agent loop instead of blocking the UI thread (lets streamed chunks render mid-turn).</summary>
        public bool AwaitChatTurnsAsynchronously { get; set; }

        /// <summary>Streaming card updates rendered so far (test / diagnostics hook).</summary>
        public int ChatStreamUpdateCount { get; private set; }

        /// <summary>Text of the last streaming card update (test hook).</summary>
        public string LastStreamedChatText { get; private set; } = "";

        private sealed class ChatStreamState
        {
            public readonly object Gate = new object();
            public readonly StringBuilder Text = new StringBuilder();
            public bool Scheduled;
            public bool Ended;
            public DateTime LastFlushUtc = DateTime.MinValue;
            public Action<string> Handler;
            public LlmHarnessAndAgentEngine Engine;
            public AvaloniaAgentFeedItem Item;
            public string Badge = "";
        }

        private ChatStreamState BeginChatStreaming(LlmHarnessAndAgentEngine eng, ByokVendor vendor)
        {
            var st = new ChatStreamState { Engine = eng };
            try { st.Badge = vendor == null ? "" : (vendor.Name ?? "") + " · " + eng.GetModelBadge(vendor); } catch { }
            var ui = MainUi;
            st.Handler = chunk =>
            {
                if (string.IsNullOrEmpty(chunk)) return;
                int delay;
                lock (st.Gate)
                {
                    if (st.Ended) return;
                    st.Text.Append(chunk);
                    if (st.Scheduled) return;
                    st.Scheduled = true;
                    double since = (DateTime.UtcNow - st.LastFlushUtc).TotalMilliseconds;
                    delay = since >= ChatStreamFrameMs ? 0 : (int)(ChatStreamFrameMs - since);
                }
                if (delay <= 0) ui.Post(() => FlushChatStream(st), DispatcherPriority.Background);
                else Task.Delay(delay).ContinueWith(_ => ui.Post(() => FlushChatStream(st), DispatcherPriority.Background));
            };
            eng.OnStreamingChunk += st.Handler;
            return st;
        }

        private void FlushChatStream(ChatStreamState st)
        {
            string text;
            lock (st.Gate)
            {
                st.Scheduled = false;
                st.LastFlushUtc = DateTime.UtcNow;
                if (st.Ended) return;
                text = st.Text.ToString();
            }
            if (windowClosed || AgentFeed == null) return;
            if (st.Item == null)
            {
                st.Item = new AvaloniaAgentFeedItem { Role = "assistant", ModelBadge = st.Badge, Content = text, Timestamp = DateTime.Now };
                AgentFeed.BeginStreamingMessage(st.Item);
            }
            else AgentFeed.UpdateStreamingMessage(st.Item, text);
            ChatStreamUpdateCount++;
            LastStreamedChatText = text;
        }

        private void EndChatStreaming(ChatStreamState st)
        {
            if (st == null) return;
            try { st.Engine.OnStreamingChunk -= st.Handler; } catch { }
            lock (st.Gate) st.Ended = true;
            if (st.Item != null) AgentFeed?.EndStreamingMessage(st.Item);
        }
    }
}
