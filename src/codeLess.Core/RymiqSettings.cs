using System;

namespace codeLess.Studio
{
    /// <summary>
    /// Rymiq AI / inline completion settings (persisted in settings.json with the other IDE settings on both UIs).
    /// Tokens and account e-mails are never stored here: see <see cref="SecureTokenStore"/>. Strict C# 5.
    /// </summary>
    public partial class IdePersistentSettings
    {
        private string rymiqBaseUrl = "";
        private string autocompleteModel = "";
        private int inlineCompletionDebounceMs;
        private string inlineCompletionExcludePatterns = "";

        /// <summary>
        /// Rymiq AI server override. "" (the default) means <see cref="RymiqEndpoints.DefaultBaseUrl"/>, so a future change
        /// of the default reaches everyone who never changed it; a stored value equal to the default is kept as "".
        /// Env CODELESS_RYMIQ_URL overrides it for development.
        /// </summary>
        public string RymiqBaseUrl
        {
            get { return rymiqBaseUrl; }
            set
            {
                string v = (value ?? "").Trim();
                string n = RymiqEndpoints.NormalizeBaseUrl(v);
                if (n != null && string.Equals(n, RymiqEndpoints.DefaultBaseUrl, StringComparison.OrdinalIgnoreCase)) v = "";
                rymiqBaseUrl = v;
            }
        }

        /// <summary>
        /// Extra file globs never sent for inline suggestions, comma- or semicolon-separated ("*.secret, config/prod/**").
        /// Appended to the built-in secret-file exclusions (<see cref="InlineCompletionExclusions"/>).
        /// </summary>
        public string InlineCompletionExcludePatterns
        {
            get { return inlineCompletionExcludePatterns; }
            set { inlineCompletionExcludePatterns = value ?? ""; }
        }

        /// <summary>Model used for BYOK inline completions (empty = the provider's selected model).</summary>
        public string AutocompleteModel
        {
            get { return autocompleteModel; }
            set { autocompleteModel = value ?? ""; }
        }

        /// <summary>Inline completion debounce in ms (0 = automatic: Rymiq AI adapts 0-150 ms to the typing rhythm, BYOK providers 260 ms).</summary>
        public int InlineCompletionDebounceMs
        {
            get { return inlineCompletionDebounceMs; }
            set { inlineCompletionDebounceMs = value < 0 ? 0 : Math.Min(value, 5000); }
        }
    }
}
