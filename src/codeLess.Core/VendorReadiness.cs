using System;

namespace codeLess.Studio
{
    /// <summary>
    /// The single "is this AI provider usable?" rule shared by the engine and both UIs. BYOK providers need an API key of at
    /// least 5 characters (unchanged rule); Rymiq AI needs a signed-in account (a UX hint — the server is the authority).
    /// Strict C# 5.
    /// </summary>
    public static class VendorReadiness
    {
        public static bool IsRymiq(ByokVendor v)
        {
            return v != null && v.Id == RymiqEndpoints.VendorId;
        }

        /// <summary>The historical BYOK rule: a non-blank API key of at least 5 characters.</summary>
        public static bool HasUsableApiKey(ByokVendor v)
        {
            return v != null && !string.IsNullOrWhiteSpace(v.ApiKey) && v.ApiKey.Trim().Length >= 5;
        }

        /// <summary>Configured = signed in (Rymiq AI, shared account) or has a usable API key (everyone else). Ollama is not special-cased here.</summary>
        public static bool IsConfigured(ByokVendor v)
        {
            return IsConfigured(v, null);
        }

        /// <param name="account">Account to consult for Rymiq AI (null = <see cref="RymiqAccountService.Shared"/>).</param>
        public static bool IsConfigured(ByokVendor v, RymiqAccountService account)
        {
            if (v == null) return false;
            if (IsRymiq(v))
            {
                RymiqAccountService a = account ?? RymiqAccountService.Shared;
                return a != null && a.IsSignedIn;
            }
            return HasUsableApiKey(v);
        }

        /// <summary>
        /// True when the engine should use another configured provider instead of <paramref name="v"/>: no vendor, or a BYOK
        /// vendor (not Ollama) with a blank key — the rule the engine always used. Rymiq AI never falls back: a signed-out
        /// selection reports "sign in" instead of silently spending a BYOK key (and BYOK fallbacks never pick Rymiq AI).
        /// </summary>
        public static bool ShouldFallBackToOtherVendor(ByokVendor v)
        {
            if (v == null) return true;
            if (IsRymiq(v)) return false;
            return v.Id != "ollama" && string.IsNullOrWhiteSpace(v.ApiKey);
        }
    }
}
