using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace codeLess.Studio
{
    /// <summary>
    /// Rymiq AI vendor plumbing for the engine: the vendor entry, the account used for its tokens, the X-Rymiq-Feature
    /// value, and inline (ghost) completions for every provider. The client sends only the tier id and the feature; the
    /// server picks models and applies its own harness, so nothing Rymiq-specific is added to prompts here. Strict C# 5.
    /// </summary>
    public partial class LlmHarnessAndAgentEngine
    {
        private RymiqAccountService _rymiqAccount;
        private string _currentTurnMode = "";

        /// <summary>Harness for hosted services that route to models server-side: a provider-agnostic prompt (no model family assumptions).</summary>
        public const string ManagedNeutralHarnessId = "managed-neutral";

        /// <summary>The provider-agnostic harness profile used by <see cref="ManagedNeutralHarnessId"/>.</summary>
        public static LlmHarnessProfile CreateManagedNeutralHarness()
        {
            LlmHarnessProfile h = new LlmHarnessProfile();
            h.Id = ManagedNeutralHarnessId;
            h.Name = "Provider-Neutral Harness (hosted services)";
            h.TargetFamily = "Any (model chosen by the service)";
            h.EditProtocol = "SEARCH_REPLACE_XML";
            h.SupportsThinkingBlock = false;
            h.SupportsFimCompletion = true;
            h.ContextTokenBudget = 64000;
            h.RecommendedTemp = 0.15;
            h.Description = "Generic tool-calling harness with no model-family specific instructions, for services that pick the model themselves.";
            h.SystemPromptDirective = "Inspect files with tools before editing, then emit exact SEARCH/REPLACE blocks. Never abbreviate code with comments.";
            return h;
        }

        /// <summary>
        /// Account whose tokens authenticate the "rymiq" vendor (default: <see cref="RymiqAccountService.Shared"/>). Tests
        /// inject their own instance; isolated copies and subagents share it.
        /// </summary>
        public RymiqAccountService RymiqAccount
        {
            get { return _rymiqAccount ?? RymiqAccountService.Shared; }
            set
            {
                _rymiqAccount = value;
                if (value != null && Vendors != null)
                {
                    foreach (ByokVendor v in Vendors)
                        if (VendorReadiness.IsRymiq(v)) v.BaseUrl = value.VendorBaseUrl;
                }
            }
        }

        /// <summary>The "rymiq" vendor entry (tiers economy / balanced / high-thinking; no API key, no env var).</summary>
        public static ByokVendor CreateRymiqVendor(IdePersistentSettings settings)
        {
            ByokVendor v = new ByokVendor();
            v.Id = RymiqEndpoints.VendorId;
            v.Name = RymiqEndpoints.VendorName;
            v.Badge = "Hosted";
            v.BaseUrl = RymiqEndpoints.VendorBaseUrl(RymiqEndpoints.ResolveBaseUrl(settings));
            v.ApiKey = "";
            v.SelectedModel = RymiqModels.Balanced;
            v.DefaultHarnessId = ManagedNeutralHarnessId; // provider-agnostic: the server picks the model
            v.Models = RymiqModels.TierIds;
            v.EnvVarName = null;
            return v;
        }

        /// <summary>Model text for badges: the tier label ("High Thinking") for Rymiq AI, the model id otherwise.</summary>
        public string GetModelBadge(ByokVendor vendor)
        {
            return RymiqModels.GetModelBadge(vendor, VendorReadiness.IsRymiq(vendor) ? RymiqAccount : null);
        }

        /// <summary>
        /// X-Rymiq-Feature for the current call: an explicit <see cref="RymiqFeature.Use"/> scope wins; inside an agent turn
        /// the mode decides (ctrl_k = inline_edit, ask = chat, otherwise agent); one-shot calls default to chat.
        /// </summary>
        private string ResolveRymiqFeature()
        {
            string f = RymiqFeature.Current;
            if (!string.IsNullOrEmpty(f)) return f;
            if (SubagentDepth > 0) return RymiqFeature.Agent;
            if (InTurnOfThisEngine) return RymiqFeature.ForAgentMode(_currentTurnMode);
            return RymiqFeature.Chat;
        }

        internal static void ApplyRymiqHeaders(HttpWebRequest req, string bearer, string feature)
        {
            req.Headers["Authorization"] = "Bearer " + bearer;
            req.Headers["X-Rymiq-Client"] = RymiqEndpoints.ClientHeader;
            req.Headers["X-Rymiq-Feature"] = RymiqFeature.IsValid(feature) ? feature : RymiqFeature.Chat;
            req.UserAgent = RymiqEndpoints.ClientHeader;
        }

        /// <summary>
        /// Raw completion text to insert at the caret (not post-processed; see <see cref="InlineCompletionService.PostProcess"/>).
        /// Rymiq AI: <c>/v1/complete</c> over the realtime WebSocket with HTTPS fallback. BYOK: a fill-in-the-middle chat
        /// prompt to <paramref name="vendor"/> (model <paramref name="autocompleteModel"/> when given). Throws on errors.
        /// </summary>
        public Task<string> RequestInlineCompletionRawAsync(ByokVendor vendor, InlineCompletionContext ctx, string autocompleteModel, CancellationToken ct)
        {
            return RequestInlineCompletionRawAsync(vendor, ctx, autocompleteModel, null, ct);
        }

        /// <summary>Raw completion; Rymiq AI over the WebSocket also streams the first line of a block to <paramref name="onPartial"/>.</summary>
        public async Task<string> RequestInlineCompletionRawAsync(ByokVendor vendor, InlineCompletionContext ctx, string autocompleteModel, Action<string> onPartial, CancellationToken ct)
        {
            if (vendor == null || ctx == null) return "";
            ct.ThrowIfCancellationRequested();
            if (VendorReadiness.IsRymiq(vendor))
            {
                RymiqCompletionRequest r = new RymiqCompletionRequest();
                r.Prefix = ctx.Prefix;
                r.Suffix = ctx.Suffix;
                r.Language = ctx.Language;
                r.Path = ctx.RelativePath;
                r.Intent = string.IsNullOrEmpty(ctx.Intent) ? "typing" : ctx.Intent;
                return await RymiqAccount.Realtime.CompleteAsync(r, onPartial, ct).ConfigureAwait(false);
            }
            ByokVendor v = vendor;
            if (!string.IsNullOrWhiteSpace(autocompleteModel))
            {
                v = CloneVendor(vendor);
                v.SelectedModel = autocompleteModel.Trim();
            }
            string sys, user;
            BuildFimPrompt(ctx, out sys, out user);
            // The token aborts the HTTP request of a superseded completion (the next keystroke cancels it).
            string raw = await CallByokVendorAsync(v, sys, user, 0.05, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (raw != null && raw.StartsWith("Error: ", StringComparison.Ordinal)) return "";
            return raw ?? "";
        }

        /// <summary>Generic fill-in-the-middle prompt for BYOK chat models: asks for the insertion only.</summary>
        public static void BuildFimPrompt(InlineCompletionContext ctx, out string system, out string user)
        {
            system =
                "You are a code completion engine inside an IDE. The user's file is shown with a <CURSOR> marker. " +
                "Reply with ONLY the exact text to insert at <CURSOR>: no explanation, no markdown fences, and do not repeat " +
                "any code that already appears before or after the cursor. Prefer completing the current line or statement; " +
                "never more than a few lines. Match the file's indentation and style. If nothing useful fits, reply with nothing.";
            StringBuilder sb = new StringBuilder();
            string path = ctx == null ? "" : (ctx.RelativePath ?? "");
            string lang = ctx == null ? "" : (ctx.Language ?? "");
            if (path.Length > 0 || lang.Length > 0)
                sb.Append("File: ").Append(path.Length > 0 ? path : "(untitled)").Append(lang.Length > 0 ? " (" + lang + ")" : "").Append('\n');
            sb.Append("<FILE>\n");
            if (ctx != null) sb.Append(ctx.Prefix ?? "");
            sb.Append("<CURSOR>");
            if (ctx != null) sb.Append(ctx.Suffix ?? "");
            sb.Append("\n</FILE>\nText to insert at <CURSOR>:");
            user = sb.ToString();
        }
    }
}
